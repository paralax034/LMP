using Avalonia;
using Avalonia.Input;
using LMP.Tests.Framework;
using LMP.UI.Controls;

namespace LMP.Tests.Unit;

public static class ScrollSnapTests
{
    [TestMethod(TestCategory.Unit, "Ribbon wheel: same-direction accumulation, visible-offset reversal", Group = TestGroups.System)]
    public static Task TestRibbonAccumulationAsync()
    {
        TestAssert.Equal(420.0, RibbonWheel.AccumulatedTarget(25, 140, 2000, -2, 140, true));
        TestAssert.Equal(140.0, RibbonWheel.AccumulatedTarget(220, 840, 2000, 1, 140, true));
        TestAssert.Equal(0.0, RibbonWheel.AccumulatedTarget(0, 840, 2000, 1, 140, true));
        TestAssert.Equal(185.0, RibbonWheel.AccumulatedTarget(220, 840, 2000, 0.25, 140, true));
        TestAssert.Equal(1000.0, RibbonWheel.AccumulatedTarget(920, 980, 1000, -3, 140, true));
        TestAssert.Equal(980.0, RibbonWheel.AccumulatedTarget(1000, 1000, 1000, 1, 140, false));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Scroll: whole library rows, multi-notch accumulation, reversal and clipped bounds", Group = TestGroups.System)]
    public static Task TestVerticalWheelTargetsAsync()
    {
        const double row = 340;
        const double max = 5000;
        TestAssert.Equal(row, SnapScrollHelper.GetWheelTarget(0, 0, max, -1, row, 1, false));
        TestAssert.Equal(3 * row, SnapScrollHelper.GetWheelTarget(80, row, max, -2, row, 1, true));
        TestAssert.Equal(2 * row, SnapScrollHelper.GetWheelTarget(900, 6 * row, max, 1, row, 1, true));
        TestAssert.Equal(0.0, SnapScrollHelper.GetWheelTarget(80, 6 * row, max, 1, row, 1, true));
        TestAssert.Equal(max, SnapScrollHelper.GetWheelTarget(4900, 4900, max, -3, row, 1, false));
        TestAssert.Equal(14 * row, SnapScrollHelper.GetWheelTarget(max, max, max, 1, row, 1, false));
        TestAssert.Equal(6 * 62.0, SnapScrollHelper.GetWheelTarget(0, 0, max, -3, 62, 2, false));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Scroll: fractional, horizontal, modified, and non-mouse inputs remain native", Group = TestGroups.System)]
    public static Task TestVerticalWheelAdmissionAsync()
    {
        TestAssert.True(SnapScrollHelper.IsDiscreteVerticalWheel(new Vector(0, -3), KeyModifiers.None, PointerType.Mouse));
        TestAssert.False(SnapScrollHelper.IsDiscreteVerticalWheel(new Vector(0, -0.5), KeyModifiers.None, PointerType.Mouse));
        TestAssert.False(SnapScrollHelper.IsDiscreteVerticalWheel(new Vector(0.25, -1), KeyModifiers.None, PointerType.Mouse));
        TestAssert.False(SnapScrollHelper.IsDiscreteVerticalWheel(new Vector(0, -1), KeyModifiers.Shift, PointerType.Mouse));
        TestAssert.False(SnapScrollHelper.IsDiscreteVerticalWheel(new Vector(0, -1), KeyModifiers.Control, PointerType.Mouse));
        TestAssert.False(SnapScrollHelper.IsDiscreteVerticalWheel(new Vector(0, -1), KeyModifiers.None, PointerType.Touch));
        TestAssert.False(SnapScrollHelper.IsDiscreteVerticalWheel(new Vector(0, 0), KeyModifiers.None, PointerType.Mouse));
        TestAssert.False(SnapScrollHelper.IsDiscreteVerticalWheel(new Vector(0, double.NaN), KeyModifiers.None, PointerType.Mouse));
        return Task.CompletedTask;
    }
}
