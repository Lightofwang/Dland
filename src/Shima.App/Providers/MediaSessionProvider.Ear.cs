using Windows.Media.Control;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Shima.Providers;

public sealed partial class MediaSessionProvider
{
    internal const int EarResumePausedWaitMaxMs = 500;
    internal const int EarResumePausedPollMs = 25;

    // 始终向摘耳当时的会话发送指令。一次切歌、切会话或重新开播都会使旧恢复请求失效。
    internal EarMediaTarget? CaptureEarTarget(Func<MediaSessionProvider?> mediaProvider)
    {
        GlobalSystemMediaTransportControlsSession session;
        long generation;
        bool playing;
        lock (_stateLock)
        {
            if (_disposed || _session is null) return null;
            session = _session;
            generation = _earPlaybackGeneration;
            playing = _cachedSessionPlaying || _timerWasPlaying;
        }

        bool IsCurrent()
        {
            if (!ReferenceEquals(mediaProvider(), this)) return false;
            lock (_stateLock)
                return !_disposed && ReferenceEquals(_session, session) && generation == _earPlaybackGeneration;
        }

        Task<bool> SendAsync(bool pause, CancellationToken token) => SendEarCommandAsync(
            pause,
            () => session.GetPlaybackInfo()?.PlaybackStatus,
            IsCurrent,
            ct => session.TryPauseAsync().AsTask(ct),
            ct => session.TryPlayAsync().AsTask(ct),
            ct => session.TryTogglePlayPauseAsync().AsTask(ct),
            token);

        return new EarMediaTarget(playing, IsCurrent, ct => SendAsync(true, ct), ct => SendAsync(false, ct));
    }

    internal static async Task<bool> SendEarCommandAsync(
        bool pause,
        Func<PlaybackStatus?> getStatus,
        Func<bool> isCurrent,
        Func<CancellationToken, Task<bool>> tryPauseAsync,
        Func<CancellationToken, Task<bool>> tryPlayAsync,
        Func<CancellationToken, Task<bool>> tryToggleAsync,
        CancellationToken token,
        int resumeWaitMaxMs = EarResumePausedWaitMaxMs,
        int resumePollMs = EarResumePausedPollMs)
    {
        if (pause)
        {
            bool CanPause() => getStatus() == PlaybackStatus.Playing
                && isCurrent() && !token.IsCancellationRequested;

            if (!CanPause()) return false;
            if (await tryPauseAsync(token).ConfigureAwait(false)) return true;

            // 仅支持 Toggle 的播放器也必须重新核对原会话、状态和取消标记。
            return CanPause() && await tryToggleAsync(token).ConfigureAwait(false);
        }

        if (!isCurrent() || token.IsCancellationRequested) return false;

        var status = getStatus();
        if (status == PlaybackStatus.Playing && resumeWaitMaxMs > 0)
        {
            // 极速摘戴时 TryPauseAsync 刚被播放器异步受理，SMTC 状态可能短时间仍为 Playing；
            // 轮询等待其落入 Paused（期间一旦代次失效或取消立即退出），避免漏发恢复指令。
            var stepMs = Math.Max(1, resumePollMs);
            var waitedMs = 0;
            while (waitedMs < resumeWaitMaxMs && status == PlaybackStatus.Playing
                && isCurrent() && !token.IsCancellationRequested)
            {
                var delayMs = Math.Min(stepMs, resumeWaitMaxMs - waitedMs);
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                waitedMs += delayMs;
                status = getStatus();
            }
        }

        if (!isCurrent() || token.IsCancellationRequested) return false;

        if (status == PlaybackStatus.Paused)
        {
            if (await tryPlayAsync(token).ConfigureAwait(false)) return true;

            // 仅在仍确认为 Paused、同代次且未取消时才允许回退 Toggle，防止把已播状态反向暂停。
            return getStatus() == PlaybackStatus.Paused
                && isCurrent()
                && !token.IsCancellationRequested
                && await tryToggleAsync(token).ConfigureAwait(false);
        }

        // 若超时后状态仍停留在 Playing（异步暂停尚未生效或被忽略），只发幂等的 TryPlayAsync，绝不走 Toggle。
        if (status == PlaybackStatus.Playing)
            return await tryPlayAsync(token).ConfigureAwait(false);

        return false;
    }
}
