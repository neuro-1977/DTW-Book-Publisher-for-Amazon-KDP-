using System.Drawing;

namespace DtwBookPublisher.Core.Services;

/// <summary>
/// Modular pure-math helper for native Windows borderless Aero Snap,
/// multi-monitor maximize work-area clamping, and safe restore bounds.
/// Ported cleanly from Serenity's windowing contract with zero coupling.
/// </summary>
public static class WindowSnapMath
{
    /// <summary>
    /// Computes Win32 MINMAXINFO maximize position/size relative to the active monitor's origin,
    /// respecting the OS work area (taskbar stays accessible on compact laptop screens).
    /// </summary>
    public static Rectangle CalculateMaximizeWorkAreaBounds(Rectangle monitorBounds, Rectangle workArea)
    {
        if (monitorBounds.Width <= 0 || monitorBounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(monitorBounds));
        if (workArea.Width <= 0 || workArea.Height <= 0)
            return new Rectangle(0, 0, monitorBounds.Width, monitorBounds.Height);

        return new Rectangle(
            x: workArea.Left - monitorBounds.Left,
            y: workArea.Top - monitorBounds.Top,
            width: workArea.Width,
            height: workArea.Height);
    }

    /// <summary>
    /// Computes centered restore bounds clamped strictly within the active monitor's work area,
    /// sized cleanly for windowed laptop work without spilling off-screen.
    /// </summary>
    public static Rectangle CalculateRestoreBounds(Rectangle workArea, Size minimumSize)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(workArea));

        var targetWidth = Math.Min(workArea.Width, Math.Max((int)(workArea.Width * 0.82), minimumSize.Width));
        var targetHeight = Math.Min(workArea.Height, Math.Max((int)(workArea.Height * 0.84), minimumSize.Height));
        return new Rectangle(
            workArea.Left + (workArea.Width - targetWidth) / 2,
            workArea.Top + (workArea.Height - targetHeight) / 2,
            targetWidth,
            targetHeight);
    }
}
