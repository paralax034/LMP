namespace LMP.UI.Controls;

public partial class TrackListControl
{
    internal long ScrollIntentRevision => _snapScroll?.IntentRevision ?? 0;
    internal long ManualScrollIntentRevision => Volatile.Read(ref _snapScroll)?.ManualIntentRevision ?? 0;
}
