using Windows.Media.Control;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Shima.Providers;

public sealed partial class MediaSessionProvider
{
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
            playing = _timerWasPlaying;
        }

        bool IsCurrent()
        {
            if (!ReferenceEquals(mediaProvider(), this)) return false;
            lock (_stateLock)
                return !_disposed && ReferenceEquals(_session, session) && generation == _earPlaybackGeneration;
        }

        async Task<bool> SendAsync(bool pause, CancellationToken token)
        {
            var expected = pause ? PlaybackStatus.Playing : PlaybackStatus.Paused;
            bool CanSend() => session.GetPlaybackInfo()?.PlaybackStatus == expected
                && IsCurrent() && !token.IsCancellationRequested;

            if (!CanSend()) return false;
            var operation = pause ? session.TryPauseAsync() : session.TryPlayAsync();
            if (await operation.AsTask(token).ConfigureAwait(false)) return true;

            // 仅支持 Toggle 的播放器也必须重新核对原会话、状态和取消标记。
            return CanSend() && await session.TryTogglePlayPauseAsync().AsTask(token).ConfigureAwait(false);
        }

        return new EarMediaTarget(playing, IsCurrent, ct => SendAsync(true, ct), ct => SendAsync(false, ct));
    }
}
