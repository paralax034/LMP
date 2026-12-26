using Avalonia.Controls;

namespace LMP.UI.Controls;

/// <summary>A regular accessible button scoped to track-row styles.</summary>
public sealed class TrackSurfaceButton : Button
{
    protected override Type StyleKeyOverride => typeof(TrackSurfaceButton);
}
