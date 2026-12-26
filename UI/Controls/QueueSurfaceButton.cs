using Avalonia.Controls;

namespace LMP.UI.Controls;

/// <summary>A regular accessible button whose style scope is restricted to the queue's repeated surfaces.</summary>
public sealed class QueueSurfaceButton : Button
{
    protected override Type StyleKeyOverride => typeof(QueueSurfaceButton);
}
