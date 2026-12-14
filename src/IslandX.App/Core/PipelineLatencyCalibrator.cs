using System;
using System.Collections.Generic;

namespace IslandX.Core;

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

    /// <summary>
    /// 在媒体会话发布播放状态时调用，记录中途暂停与续播窗口。
    /// </summary>
    public void ObservePlayback(
        string? sourceAppId,
        bool isPlaying,
        TimeSpan position,
        TimeSpan? duration,
        int baselineLeadMs,
        long nowTickMs,
        long lastAudioSignalTickMs)
    {
        var key = NormalizePlayerKey(sourceAppId);
        if (key is null) return;

        lock (_gate)
        {
            if (!_players.TryGetValue(key, out var st))
            {
                st = new PlayerState();
                _players[key] = st;
            }

            if (!isPlaying)
            {
                if (st.WasPlaying || st.LastPausedTickMs == 0)
                    st.LastPausedTickMs = nowTickMs;
                st.WasPlaying = false;
                st.HasPendingResume = false;
                return;
            }

            var resumedFromPause = !st.WasPlaying && st.LastPausedTickMs > 0;
            st.WasPlaying = true;

            if (!resumedFromPause)
            {
                // 超出最大窗口自动作废待采样臂，避免把后续无关声音算作起播延迟
                if (st.HasPendingResume && nowTickMs - st.PendingResumeTickMs > MaxValidObservedLeadMs)
                    st.HasPendingResume = false;
                return;
            }

            var pausedMs = nowTickMs - st.LastPausedTickMs;
            var silentMs = lastAudioSignalTickMs <= 0 ? long.MaxValue : nowTickMs - lastAudioSignalTickMs;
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
    {
        updatedPlayerKey = null;
        newDeltaMs = 0;

        lock (_gate)
        {
            foreach (var (key, st) in _players)
            {
                if (!st.HasPendingResume) continue;
                var lead = onsetTickMs - st.PendingResumeTickMs;
                st.HasPendingResume = false;

                if (lead < MinValidObservedLeadMs || lead > MaxValidObservedLeadMs)
                    continue;

                var clampedLead = (int)lead;
                st.Samples[st.WriteIndex] = clampedLead;
                st.WriteIndex = (st.WriteIndex + 1) % WindowSize;
                if (st.Count < WindowSize) st.Count++;

                st.MedianMs = ComputeMedian(st.Samples, st.Count);
                if (st.Count >= MinSamplesToApply)
                {
                    updatedPlayerKey = key;
                    newDeltaMs = Math.Clamp(st.MedianMs - st.PendingBaselineLeadMs, -MaxDeltaFromBaselineMs, MaxDeltaFromBaselineMs);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 返回当前播放器相对固定基准的实测自校准修正量（毫秒）；未凑足采样数时返回 0。
    /// 正数表示实测播放器比基准更领先（需要多扣），负数表示实测比基准更紧（少扣）。
    /// </summary>
    public int GetCalibrationDeltaMs(string? sourceAppId, int baselineLeadMs)
    {
        var key = NormalizePlayerKey(sourceAppId);
        if (key is null) return 0;

        lock (_gate)
        {
            if (!_players.TryGetValue(key, out var st) || st.Count < MinSamplesToApply)
                return 0;

            return Math.Clamp(st.MedianMs - Math.Max(0, baselineLeadMs), -MaxDeltaFromBaselineMs, MaxDeltaFromBaselineMs);
        }
    }

    public int GetEffectivePipelineLeadMs(string? sourceAppId, int baselineLeadMs)
    {
        var baseVal = Math.Max(0, baselineLeadMs);
        var delta = GetCalibrationDeltaMs(sourceAppId, baseVal);
        return Math.Clamp(baseVal + delta, 0, 500);
    }

    public int GetSampleCount(string? sourceAppId)
    {
        var key = NormalizePlayerKey(sourceAppId);
        if (key is null) return 0;

        lock (_gate)
        {
            return _players.TryGetValue(key, out var st) ? st.Count : 0;
        }
    }

    internal static string? NormalizePlayerKey(string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId)) return null;
        var trimmed = sourceAppId.Trim();
        if (trimmed.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase))
            return "cloudmusic";
        return trimmed.ToLowerInvariant();
    }

    private static int ComputeMedian(int[] buffer, int count)
    {
        Span<int> tmp = stackalloc int[WindowSize];
        for (var i = 0; i < count; i++) tmp[i] = buffer[i];
        tmp[..count].Sort();
        return tmp[count / 2];
    }
}
