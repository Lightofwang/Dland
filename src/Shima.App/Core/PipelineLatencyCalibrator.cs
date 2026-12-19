using System;
using System.Collections.Generic;

namespace Shima.Core;

/// <summary>
/// 基于 WASAPI 首帧出声（静音 → 有声）与 SMTC 中途续播时刻的播放器真实管道延迟自校准器。
/// 严格只在歌曲中段（距首尾 ≥ 5s）且暂停静音 ≥ 450ms 后重新起播时采样，避免把歌曲前奏留白或系统提示音误判为延迟；
/// 采用最近 5 次采样的滚动中位数并在基准值 ±150ms 护栏内平滑生效，防止单次卡顿或缓冲异常带偏全曲歌词与彩窗节拍。
/// </summary>
public sealed class PipelineLatencyCalibrator
{
    public const int MinResumePositionMs = 5_000;
    public const int MinRemainingBeforeEndMs = 5_000;
    public const long MinSilenceBeforeResumeMs = 450;
    public const long MinValidObservedLeadMs = 40;
    public const long MaxValidObservedLeadMs = 550;
    public const int MinSamplesToApply = 2;
    public const int WindowSize = 5;
    public const int MaxDeltaFromBaselineMs = 150;
    public const long StutterGuardWindowMs = 600;

    private sealed class PlayerState
    {
        public readonly int[] Samples = new int[WindowSize];
        public int Count;
        public int WriteIndex;
        public int MedianMs;
        public bool HasPendingResume;
        public long PendingResumeTickMs;
        public int PendingBaselineLeadMs;
        public long LastPausedTickMs;
        public bool WasPlaying;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, PlayerState> _players = new(StringComparer.OrdinalIgnoreCase);
    private string _outputDeviceKey = "";
    private long _anonymousDeviceEpoch;

    /// <summary>当前是否存在等待首帧出声采样的活跃续播臂（供 AudioPulse 临时关闭静音轮询退避）。</summary>
    public bool HasPendingResume
    {
        get
        {
            lock (_gate)
            {
                foreach (var st in _players.Values)
                {
                    if (st.HasPendingResume) return true;
                }
                return false;
            }
        }
    }

    /// <summary>切换当前音频输出设备键（保留不同设备的独立采样桶），并在切换时立刻作废所有待采样臂。</summary>
    public void SetOutputDevice(string? outputDeviceId)
    {
        var nextKey = string.IsNullOrWhiteSpace(outputDeviceId) ? "" : outputDeviceId.Trim();
        lock (_gate)
        {
            if (string.Equals(_outputDeviceKey, nextKey, StringComparison.OrdinalIgnoreCase))
                return;

            _outputDeviceKey = nextKey;
            ClearPendingArmsLocked(resetPauseBaseline: true);
        }
    }

    /// <summary>
    /// 音频输出设备变化时调用：立即作废全部待采样臂；若未提供新设备 ID 则推进匿名设备纪元，
    /// 防止旧设备的管道延迟样本继续用于新设备。
    /// </summary>
    public void OnAudioOutputChanged(string? newOutputDeviceId = null)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(newOutputDeviceId))
            {
                _outputDeviceKey = newOutputDeviceId.Trim();
            }
            else
            {
                _anonymousDeviceEpoch++;
                _outputDeviceKey = $"#anon:{_anonymousDeviceEpoch}";
            }

            ClearPendingArmsLocked(resetPauseBaseline: true);
        }
    }

    /// <summary>
    /// 切歌、切会话、停止或主动 seek 时作废所有待采样臂，避免把新曲前奏或跳转缓冲误测为续播延迟。
    /// </summary>
    public void InvalidatePending(bool resetPauseBaseline = true)
    {
        lock (_gate)
        {
            ClearPendingArmsLocked(resetPauseBaseline);
        }
    }

    private void ClearPendingArmsLocked(bool resetPauseBaseline)
    {
        foreach (var st in _players.Values)
        {
            st.HasPendingResume = false;
            if (resetPauseBaseline)
            {
                st.LastPausedTickMs = 0;
                st.WasPlaying = false;
            }
        }
    }

    private string BuildScopedKeyLocked(string playerKey)
        => string.IsNullOrEmpty(_outputDeviceKey) ? playerKey : $"{_outputDeviceKey}\0{playerKey}";

    private static bool IsStutterNear(long tickMs, long lastStutterTickMs)
        => lastStutterTickMs > 0 && tickMs >= lastStutterTickMs && tickMs - lastStutterTickMs <= StutterGuardWindowMs;

    private static bool IsStutterDuringPendingWindow(long pendingResumeTickMs, long endTickMs, long lastStutterTickMs)
        => lastStutterTickMs > 0
            && lastStutterTickMs >= pendingResumeTickMs - StutterGuardWindowMs
            && lastStutterTickMs <= endTickMs + 50;

    /// <summary>
    /// 在媒体会话发布播放状态时调用，记录中途暂停与续播窗口。
    /// 仅当 WASAPI 采集处于已预热就绪状态、静音观测时长充足且邻近窗口未发生卡顿/休眠时才武装采样，
    /// 避免把冷启动耗时或电脑卡顿抖动算作播放器延迟。
    /// </summary>
    public void ObservePlayback(
        string? sourceAppId,
        bool isPlaying,
        TimeSpan position,
        TimeSpan? duration,
        int baselineLeadMs,
        long nowTickMs,
        long lastAudioSignalTickMs,
        bool audioCaptureReady = true,
        long captureStartedTickMs = 0,
        string? genreTag = null,
        long lastStutterTickMs = 0,
        long osSleepMs = 0)
    {
        var playerKey = NormalizePlayerKey(sourceAppId, genreTag);
        if (playerKey is null) return;

        lock (_gate)
        {
            var scopedKey = BuildScopedKeyLocked(playerKey);
            if (!_players.TryGetValue(scopedKey, out var st))
            {
                st = new PlayerState();
                _players[scopedKey] = st;
            }

            if (!isPlaying)
            {
                if (st.WasPlaying || st.LastPausedTickMs == 0)
                    st.LastPausedTickMs = nowTickMs;
                st.WasPlaying = false;
                st.HasPendingResume = false;
                return;
            }

            // 防止旧播放器的待采样臂跨会话串用到当前活跃播放器
            foreach (var (otherKey, otherState) in _players)
            {
                if (!ReferenceEquals(otherState, st))
                    otherState.HasPendingResume = false;
            }

            var resumedFromPause = !st.WasPlaying && st.LastPausedTickMs > 0;
            st.WasPlaying = true;

            if (!resumedFromPause)
            {
                // 超出最大窗口、或等待首帧出声期间发生系统休眠/线程卡顿，自动作废待采样臂
                if (st.HasPendingResume
                    && (nowTickMs - st.PendingResumeTickMs > MaxValidObservedLeadMs
                        || osSleepMs > 0
                        || IsStutterDuringPendingWindow(st.PendingResumeTickMs, nowTickMs, lastStutterTickMs)))
                {
                    st.HasPendingResume = false;
                }
                return;
            }

            if (!audioCaptureReady || osSleepMs > 0 || IsStutterNear(nowTickMs, lastStutterTickMs))
            {
                st.HasPendingResume = false;
                return;
            }

            if (captureStartedTickMs > 0
                && (nowTickMs < captureStartedTickMs || nowTickMs - captureStartedTickMs < MinSilenceBeforeResumeMs))
            {
                // WASAPI 采集刚刚冷启动不足 450ms，无法确认暂停前后的真实静音基线，跳过本次采样
                st.HasPendingResume = false;
                return;
            }

            var pausedMs = nowTickMs - st.LastPausedTickMs;
            long silentMs;
            if (lastAudioSignalTickMs > 0)
                silentMs = nowTickMs - lastAudioSignalTickMs;
            else if (captureStartedTickMs > 0)
                silentMs = nowTickMs - captureStartedTickMs;
            else
                silentMs = long.MaxValue;

            var posMs = position.TotalMilliseconds;
            var endOk = duration is not { } dur
                || dur <= TimeSpan.Zero
                || (dur.TotalMilliseconds - posMs) >= MinRemainingBeforeEndMs;

            if (pausedMs >= MinSilenceBeforeResumeMs
                && silentMs >= MinSilenceBeforeResumeMs
                && posMs >= MinResumePositionMs
                && endOk)
            {
                st.HasPendingResume = true;
                st.PendingResumeTickMs = nowTickMs;
                st.PendingBaselineLeadMs = Math.Max(0, baselineLeadMs);
            }
            else
            {
                st.HasPendingResume = false;
            }
        }
    }

    /// <summary>
    /// 当 WASAPI 环回从静音恢复到首帧有效出声时调用；若命中有效中途续播窗口则返回 true 表示校准值已更新。
    /// </summary>
    public bool ObserveAudioOnset(long onsetTickMs, out string? updatedPlayerKey, out int newDeltaMs)
        => ObserveAudioOnset(onsetTickMs, expectedSourceAppId: null, out updatedPlayerKey, out newDeltaMs, expectedGenreTag: null);

    /// <summary>
    /// 按当前活跃播放器过滤首帧出声采样：仅允许匹配指定播放器（且属于当前输出设备桶）的待采样臂落样，
    /// 并顺手清理其他过期/无关播放器的残留待采样臂。若续播到首帧出声窗口内检测到采集卡顿，直接丢弃该样本。
    /// </summary>
    public bool ObserveAudioOnset(
        long onsetTickMs,
        string? expectedSourceAppId,
        out string? updatedPlayerKey,
        out int newDeltaMs,
        string? expectedGenreTag = null,
        long lastStutterTickMs = 0)
    {
        updatedPlayerKey = null;
        newDeltaMs = 0;

        var filterSpecified = expectedSourceAppId is not null || expectedGenreTag is not null;
        var expectedPlayerKey = filterSpecified ? NormalizePlayerKey(expectedSourceAppId, expectedGenreTag) : null;

        lock (_gate)
        {
            if (filterSpecified && expectedPlayerKey is null)
            {
                ClearPendingArmsLocked(resetPauseBaseline: false);
                return false;
            }

            if (expectedPlayerKey is not null)
            {
                var targetScopedKey = BuildScopedKeyLocked(expectedPlayerKey);
                PlayerState? targetState = null;
                foreach (var (scopedKey, st) in _players)
                {
                    if (string.Equals(scopedKey, targetScopedKey, StringComparison.OrdinalIgnoreCase))
                        targetState = st;
                    else
                        st.HasPendingResume = false;
                }

                if (targetState is null || !targetState.HasPendingResume)
                    return false;

                return TryCommitOnsetLocked(expectedPlayerKey, targetState, onsetTickMs, lastStutterTickMs, out updatedPlayerKey, out newDeltaMs);
            }

            var prefix = string.IsNullOrEmpty(_outputDeviceKey) ? "" : _outputDeviceKey + "\0";
            var committed = false;
            foreach (var (scopedKey, st) in _players)
            {
                if (!st.HasPendingResume) continue;

                if (prefix.Length > 0 && !scopedKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    st.HasPendingResume = false;
                    continue;
                }

                var playerKey = prefix.Length > 0 ? scopedKey[prefix.Length..] : scopedKey;
                if (!committed && TryCommitOnsetLocked(playerKey, st, onsetTickMs, lastStutterTickMs, out updatedPlayerKey, out newDeltaMs))
                {
                    committed = true;
                }
                else
                {
                    st.HasPendingResume = false;
                }
            }

            return committed;
        }
    }

    private static bool TryCommitOnsetLocked(
        string playerKey,
        PlayerState st,
        long onsetTickMs,
        long lastStutterTickMs,
        out string? updatedPlayerKey,
        out int newDeltaMs)
    {
        updatedPlayerKey = null;
        newDeltaMs = 0;

        var lead = onsetTickMs - st.PendingResumeTickMs;
        var stuttered = IsStutterDuringPendingWindow(st.PendingResumeTickMs, onsetTickMs, lastStutterTickMs);
        st.HasPendingResume = false;

        if (stuttered || lead < MinValidObservedLeadMs || lead > MaxValidObservedLeadMs)
            return false;

        var clampedLead = (int)lead;
        st.Samples[st.WriteIndex] = clampedLead;
        st.WriteIndex = (st.WriteIndex + 1) % WindowSize;
        if (st.Count < WindowSize) st.Count++;

        st.MedianMs = ComputeMedian(st.Samples, st.Count);
        if (st.Count >= MinSamplesToApply)
        {
            updatedPlayerKey = playerKey;
            newDeltaMs = Math.Clamp(st.MedianMs - st.PendingBaselineLeadMs, -MaxDeltaFromBaselineMs, MaxDeltaFromBaselineMs);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 返回当前播放器相对固定基准的实测自校准修正量（毫秒）；未凑足采样数时返回 0。
    /// 正数表示实测播放器比基准更领先（需要多扣），负数表示实测比基准更紧（少扣）。
    /// </summary>
    public int GetCalibrationDeltaMs(string? sourceAppId, int baselineLeadMs, string? genreTag = null)
    {
        var playerKey = NormalizePlayerKey(sourceAppId, genreTag);
        if (playerKey is null) return 0;

        lock (_gate)
        {
            var scopedKey = BuildScopedKeyLocked(playerKey);
            if (!_players.TryGetValue(scopedKey, out var st) || st.Count < MinSamplesToApply)
                return 0;

            return Math.Clamp(st.MedianMs - Math.Max(0, baselineLeadMs), -MaxDeltaFromBaselineMs, MaxDeltaFromBaselineMs);
        }
    }

    public int GetEffectivePipelineLeadMs(string? sourceAppId, int baselineLeadMs, string? genreTag = null)
    {
        var baseVal = Math.Max(0, baselineLeadMs);
        var delta = GetCalibrationDeltaMs(sourceAppId, baseVal, genreTag);
        return Math.Clamp(baseVal + delta, 0, 500);
    }

    public int GetSampleCount(string? sourceAppId, string? genreTag = null)
    {
        var playerKey = NormalizePlayerKey(sourceAppId, genreTag);
        if (playerKey is null) return 0;

        lock (_gate)
        {
            var scopedKey = BuildScopedKeyLocked(playerKey);
            return _players.TryGetValue(scopedKey, out var st) ? st.Count : 0;
        }
    }

    internal static string? NormalizePlayerKey(string? sourceAppId, string? genreTag = null)
    {
        if (LyricsService.IsNetEaseSource(sourceAppId, genreTag))
            return "cloudmusic";
        if (string.IsNullOrWhiteSpace(sourceAppId)) return null;
        return sourceAppId.Trim().ToLowerInvariant();
    }

    private static int ComputeMedian(int[] buffer, int count)
    {
        Span<int> tmp = stackalloc int[WindowSize];
        for (var i = 0; i < count; i++) tmp[i] = buffer[i];
        tmp[..count].Sort();
        var mid = count / 2;
        return (count & 1) == 1 ? tmp[mid] : (tmp[mid - 1] + tmp[mid]) / 2;
    }
}
