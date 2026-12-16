using System;
using Shima.Core;
using Shima.Interop;

namespace WeatherProbe;

/// <summary>
/// 屏幕居中重对齐与旋转自适应单元测试套件（R2 / R4）。
/// 覆盖：Surface Pro 8 横屏/竖屏 200% DPI、物理边界对称性、漂移检测、DPI 换算、Win32 消息识别。
/// </summary>
public static class CenteringTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 屏幕旋转与物理居中自检（WindowCentering，纯逻辑无状态）===");

        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok)
            {
                pass++;
                Console.WriteLine($"  ✓ {name}");
            }
            else
            {
                fail++;
                Console.WriteLine($"  ✗ {name} —— {detail}");
            }
        }

        const double CapsuleWidthDip = 640.0;

        // 1. Surface Pro 8 横屏 (2880x1920 @ 200%) DIP Left 对齐 400.0
        var sp8Landscape = new WindowCentering.MonitorWorkArea(0, 0, 2880, 1920);
        var (sp8LandLeft, sp8LandTop) = WindowCentering.Calculate(sp8Landscape, CapsuleWidthDip, 2.0);
        Check("Surface Pro 8 横屏 (2880x1920 @ 200%) DIP Left 对齐 400.0",
            Math.Abs(sp8LandLeft - 400.0) < 0.001 && Math.Abs(sp8LandTop - 0.0) < 0.001,
            $"Left={sp8LandLeft}, Top={sp8LandTop}");

        // 2. Surface Pro 8 横屏物理左右边距严格对称（左右各 800px）
        bool sp8LandSymmetric = WindowCentering.IsPhysicallySymmetric(sp8Landscape, sp8LandLeft, CapsuleWidthDip, 2.0);
        double sp8LandLeftPx = sp8LandLeft * 2.0;
        double sp8LandRightPx = 2880 - (sp8LandLeft + CapsuleWidthDip) * 2.0;
        Check("Surface Pro 8 横屏物理左右边距严格对称（左右各 800px）",
            sp8LandSymmetric && Math.Abs(sp8LandLeftPx - 800.0) < 0.001 && Math.Abs(sp8LandRightPx - 800.0) < 0.001,
            $"LeftPx={sp8LandLeftPx}, RightPx={sp8LandRightPx}, Symmetric={sp8LandSymmetric}");

        // 3. Surface Pro 8 竖屏 (1920x2880 @ 200%) DIP Left 对齐 160.0
        var sp8Portrait = new WindowCentering.MonitorWorkArea(0, 0, 1920, 2880);
        var (sp8PortLeft, sp8PortTop) = WindowCentering.Calculate(sp8Portrait, CapsuleWidthDip, 2.0);
        Check("Surface Pro 8 竖屏 (1920x2880 @ 200%) DIP Left 对齐 160.0",
            Math.Abs(sp8PortLeft - 160.0) < 0.001 && Math.Abs(sp8PortTop - 0.0) < 0.001,
            $"Left={sp8PortLeft}, Top={sp8PortTop}");

        // 4. Surface Pro 8 竖屏物理左右边距严格对称（左右各 320px）
        bool sp8PortSymmetric = WindowCentering.IsPhysicallySymmetric(sp8Portrait, sp8PortLeft, CapsuleWidthDip, 2.0);
        double sp8PortLeftPx = sp8PortLeft * 2.0;
        double sp8PortRightPx = 1920 - (sp8PortLeft + CapsuleWidthDip) * 2.0;
        Check("Surface Pro 8 竖屏物理左右边距严格对称（左右各 320px）",
            sp8PortSymmetric && Math.Abs(sp8PortLeftPx - 320.0) < 0.001 && Math.Abs(sp8PortRightPx - 320.0) < 0.001,
            $"LeftPx={sp8PortLeftPx}, RightPx={sp8PortRightPx}, Symmetric={sp8PortSymmetric}");

        // 5. 标准 1080p 显示器 (1920x1080 @ 100%) DIP Left 对齐 640.0
        var fhd = new WindowCentering.MonitorWorkArea(0, 0, 1920, 1080);
        var (fhdLeft, fhdTop) = WindowCentering.Calculate(fhd, CapsuleWidthDip, 1.0);
        Check("标准 1080p 显示器 (1920x1080 @ 100%) DIP Left 对齐 640.0",
            Math.Abs(fhdLeft - 640.0) < 0.001 && Math.Abs(fhdTop - 0.0) < 0.001,
            $"Left={fhdLeft}, Top={fhdTop}");

        // 6. 4K 高分屏 (3840x2160 @ 150%) DIP Left 对齐 960.0
        var uhd = new WindowCentering.MonitorWorkArea(0, 0, 3840, 2160);
        var (uhdLeft, uhdTop) = WindowCentering.Calculate(uhd, CapsuleWidthDip, 1.5);
        Check("4K 高分屏 (3840x2160 @ 150%) DIP Left 对齐 960.0",
            Math.Abs(uhdLeft - 960.0) < 0.001 && Math.Abs(uhdTop - 0.0) < 0.001,
            $"Left={uhdLeft}, Top={uhdTop}");

        // 7. 顶部任务栏 (80px @ 200%) Top 避让对齐 40.0 DIP
        var topBar = new WindowCentering.MonitorWorkArea(0, 80, 2880, 1920);
        var (topBarLeft, topBarTop) = WindowCentering.Calculate(topBar, CapsuleWidthDip, 2.0);
        Check("顶部任务栏 (80px @ 200%) Top 避让对齐 40.0 DIP",
            Math.Abs(topBarTop - 40.0) < 0.001 && Math.Abs(topBarLeft - 400.0) < 0.001,
            $"Left={topBarLeft}, Top={topBarTop}");

        // 8. 左侧任务栏 (120px @ 200%) 工作区物理居中对齐 430.0 DIP
        var leftBar = new WindowCentering.MonitorWorkArea(120, 0, 2880, 1920);
        var (leftBarLeft, leftBarTop) = WindowCentering.Calculate(leftBar, CapsuleWidthDip, 2.0);
        Check("左侧任务栏 (120px @ 200%) 工作区物理居中对齐 430.0 DIP",
            Math.Abs(leftBarLeft - 430.0) < 0.001 && Math.Abs(leftBarTop - 0.0) < 0.001,
            $"Left={leftBarLeft}, Top={leftBarTop}");

        // 9. 副屏 (X=2880..4800 @ 100%) DIP Left 对齐 3520.0 DIP
        var secondary = new WindowCentering.MonitorWorkArea(2880, 0, 4800, 1080);
        var (secLeft, secTop) = WindowCentering.Calculate(secondary, CapsuleWidthDip, 1.0);
        Check("副屏 (X=2880..4800 @ 100%) DIP Left 对齐 3520.0 DIP",
            Math.Abs(secLeft - 3520.0) < 0.001 && Math.Abs(secTop - 0.0) < 0.001,
            $"Left={secLeft}, Top={secTop}");

        // 10. 无漂移判定 (相同坐标)
        bool noDrift = !WindowCentering.IsDrifted(400.0, 0.0, 400.0, 0.0, tolerance: 0.5);
        Check("无漂移判定 (相同坐标)", noDrift, "相同坐标判定为漂移");

        // 11. 亚像素抖动容差 (0.3 DIP 偏差不视为漂移)
        bool subpixelNoDrift = !WindowCentering.IsDrifted(400.3, 0.2, 400.0, 0.0, tolerance: 0.5);
        Check("亚像素抖动容差 (0.3 DIP 偏差不视为漂移)", subpixelNoDrift, "0.3 DIP 偏差被判定为漂移");

        // 12. 旋转后漂移识别 (横屏 400 -> 竖屏 160 产生 240 DIP 偏差)
        bool rotDrift = WindowCentering.IsDrifted(400.0, 0.0, 160.0, 0.0, tolerance: 0.5);
        Check("旋转后漂移识别 (横屏 400 -> 竖屏 160 产生 240 DIP 偏差)", rotDrift, "旋转未识别出漂移");

        // 13. Y轴漂移识别 (Top=10 vs 0 偏差 10 DIP)
        bool yDrift = WindowCentering.IsDrifted(400.0, 10.0, 400.0, 0.0, tolerance: 0.5);
        Check("Y轴漂移识别 (Top=10 vs 0 偏差 10 DIP)", yDrift, "Y轴偏差未识别出漂移");

        // 14. 从竖屏恢复横屏后检测到需要纠偏
        double currentLeft = 160.0;
        double targetLeft = 400.0;
        bool needCorrect = WindowCentering.IsDrifted(currentLeft, 0.0, targetLeft, 0.0, tolerance: 0.5);
        Check("从竖屏恢复横屏后检测到需要纠偏", needCorrect, "恢复横屏未检测到需要纠偏");

        // 15. 纠偏后位置收敛至中心 (400, 0)
        currentLeft = targetLeft;
        bool settled = !WindowCentering.IsDrifted(currentLeft, 0.0, targetLeft, 0.0, tolerance: 0.5);
        Check("纠偏后位置收敛至中心 (400, 0)", settled, "纠偏后未收敛至中心");

        // 16. WM_DISPLAYCHANGE (0x007E) 消息正确识别
        bool msgDisplayChange = WindowCentering.IsDisplayOrDpiChanged(NativeMethods.WM_DISPLAYCHANGE)
                             && WindowCentering.IsDisplayOrDpiChanged(0x007E);
        Check("WM_DISPLAYCHANGE (0x007E) 消息正确识别", msgDisplayChange, "未能识别 WM_DISPLAYCHANGE");

        // 17. WM_DPICHANGED (0x02E0) 消息正确识别，其他无关消息被过滤
        bool msgDpiChanged = WindowCentering.IsDisplayOrDpiChanged(NativeMethods.WM_DPICHANGED)
                          && !WindowCentering.IsDisplayOrDpiChanged(0x0001)
                          && !WindowCentering.IsDisplayOrDpiChanged(0x0200);
        Check("WM_DPICHANGED (0x02E0) 消息正确识别，其他无关消息被过滤", msgDpiChanged, "未能识别 WM_DPICHANGED 或未过滤无关消息");

        // 18. PROJECT.md 契约方法 CalculatePhysicalCenteredLeft / IsPhysicallyCentered 验证通过
        double contractLeft = WindowCentering.CalculatePhysicalCenteredLeft(0, 1440, 640);
        bool centeredOk = WindowCentering.IsPhysicallyCentered(400.5, 0, 1440, 640, 1.0);
        bool centeredFail = !WindowCentering.IsPhysicallyCentered(402.0, 0, 1440, 640, 1.0);
        Check("PROJECT.md 契约方法 CalculatePhysicalCenteredLeft / IsPhysicallyCentered 验证通过",
            Math.Abs(contractLeft - 400.0) < 0.001 && centeredOk && centeredFail,
            $"ContractLeft={contractLeft}, CenteredOk={centeredOk}, CenteredFail={centeredFail}");

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }
}
