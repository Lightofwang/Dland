using System.Windows;

namespace Shima.Core;

/// <summary>
/// 系统“减少动画”偏好查询入口。
/// 读取 WPF <see cref="SystemParameters.ClientAreaAnimation"/> 与 <see cref="SystemParameters.UIEffects"/>：
/// 任意一项被系统关闭，即视为用户偏好减弱动态效果，动效层应跳过逐笔书写/过冲回弹并直接呈现稳定终态。
/// </summary>
public static class MotionPreferences
{
    /// <summary>
    /// 供自动化测试注入确定性的减少动画状态（null 表示读取真实系统设置），
    /// 避免在自检期间修改用户系统辅助功能开关或注册表。
    /// </summary>
    internal static bool? ReducedMotionOverrideForTest { get; set; }

    /// <summary>
    /// 当前是否处于系统“减少动画”模式。
    /// </summary>
    public static bool IsReducedMotion
    {
        get
        {
            if (ReducedMotionOverrideForTest is { } forced)
                return forced;

            try
            {
                // WPF 内部已对 SystemParameters 做静态缓存并在 WM_SETTINGCHANGE 时失效，热路径读取零系统调用。
                return !SystemParameters.ClientAreaAnimation || !SystemParameters.UIEffects;
            }
            catch
            {
                return false;
            }
        }
    }
}
