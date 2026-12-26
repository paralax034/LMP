using Avalonia.Controls;

namespace LMP.UI.Controls;

/// <summary>A regular accessible button scoped to the recycled playlist card styles.</summary>
public sealed class LibraryCardButton : Button
{
    protected override Type StyleKeyOverride => typeof(LibraryCardButton);
}
