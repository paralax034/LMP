namespace LMP.UI.Controls;

public partial class TrackListControl
{
    internal long ScrollIntentRevision => _snapScroll?.IntentRevision ?? 0;
}
