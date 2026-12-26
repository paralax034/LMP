using LMP.Core.Youtube.Music;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class RadioTuneTargetTests
{
    private static TrackInfo Track(int n) => new() { Id = n.ToString("D11"), Title = $"fixture-{n}" };
    private static readonly RadioOwnerContext Guest = new(null, false);

    [TestMethod(TestCategory.Unit, "Radio: menu capture uses exact occurrence or unambiguous canonical projection", Group = TestGroups.Playlists)]
    public static Task TestOccurrenceIdentityAsync()
    {
        var a = Track(1);
        var b = Track(2);
        var copy = Track(2);
        TestAssert.True(ReferenceEquals(b, RadioTuneTarget.ResolveOccurrence(copy, [a, b])));
        TestAssert.True(ReferenceEquals(b, RadioTuneTarget.ResolveOccurrence(b, [a, b, copy])));
        TestAssert.Null(RadioTuneTarget.ResolveOccurrence(Track(2), [a, b, copy]));
        TestAssert.Null(RadioTuneTarget.ResolveOccurrence(b, [a, b, b]));
        TestAssert.Null(RadioTuneTarget.ResolveOccurrence(Track(3), [a, b]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: row-target follows its occurrence, playing target follows its playback epoch", Group = TestGroups.Playlists)]
    public static Task TestMenuTargetFencesAsync()
    {
        var a = Track(1);
        var b = Track(2);
        var c = Track(3);
        var station = new RadioSession(RadioAnchor.ForTrack(Track(9))) { Owner = Guest };
        var intent = new PlaybackController.RadioIntent(7, station, station, Guest);
        var row = new RadioTuneTarget(intent, b, b.Id, 11, null);
        var header = new RadioTuneTarget(intent, a, a.Id, 11, 5);
        TestAssert.True(row.IsLive(station, 11, [a, b, c], 0, a.Id, 5));
        TestAssert.True(row.IsLive(station, 11, [a, c, b], 1, c.Id, 6));
        TestAssert.True(header.IsLive(station, 11, [a, b, c], 0, a.Id, 5));
        TestAssert.False(header.IsLive(station, 11, [a, b, c], 1, b.Id, 6));
        TestAssert.False(header.IsLive(station, 11, [a, b, c], 0, a.Id, 7));
        TestAssert.False(row.IsLive(station, 11, [a, Track(2), c], 0, a.Id, 5));
        TestAssert.False(row.IsLive(station, 11, [a, c], 0, a.Id, 5));
        TestAssert.False(row.IsLive(station, 12, [a, b], 0, a.Id, 5));
        TestAssert.False(row.IsLive(station with { }, 11, [a, b], 0, a.Id, 5));
        TestAssert.False(row.IsLive(station with { Owner = new("other", true) }, 11, [a, b], 0, a.Id, 5));
        TestAssert.False(row.IsLive(station with { StationId = Guid.NewGuid() }, 11, [a, b], 0, a.Id, 5));
        TestAssert.False(row.IsLive(station, 11, [a, b], 0, c.Id, 5));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: external seeds never protect a matching queue row and expire with station or owner", Group = TestGroups.Playlists)]
    public static Task TestExternalTuneTargetAsync()
    {
        var current = Track(1);
        var seed = new TrackInfo { Id = "yt_00000000002", Title = "external" };
        var station = new RadioSession(RadioAnchor.ForTrack(current)) { Owner = Guest };
        var intent = new PlaybackController.RadioIntent(7, station, station, Guest);
        var target = new RadioTuneTarget(intent, seed, seed.Id, 11, null) { IsExternal = true };
        TestAssert.Null(target.ProtectedOccurrence);
        TestAssert.True(target.IsLive(station, 11, [current], 0, current.Id, 1));
        TestAssert.True(target.IsLive(station, 11, [current, seed, seed], 0, current.Id, 1));
        TestAssert.False(target.IsLive(station, 12, [current], 0, current.Id, 1));
        TestAssert.False(target.IsLive(station with { }, 11, [current], 0, current.Id, 1));
        TestAssert.False(target.IsLive(station, 11, [], -1, null, 1));
        TestAssert.False((target with { Intent = intent with { Owner = new("other", true) } })
            .IsLive(station, 11, [current], 0, current.Id, 1));
        TestAssert.False((target with { PlayingSession = 1 }).IsLive(station, 11, [current], 0, current.Id, 1));
        TestAssert.False((target with { IsExternal = false }).IsLive(station, 11, [current], 0, current.Id, 1));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: retuning retains portable filters, but not server chips or the old cursor", Group = TestGroups.Playlists)]
    public static Task TestTuneStyleContractAsync()
    {
        var a = Track(1);
        var b = Track(2);
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("pY", out var filter));
        var station = new RadioSession(RadioAnchor.ForTrack(a)) { Owner = Guest, ActiveFilters = [filter],
            ServerChips = [YtmRadioFilterCatalog.DefaultAllChip], ContinuationToken = "old", UsedReseedVideoIds = ["old"] };
        TestAssert.Equal(RadioTuneState.AlreadySeed, PlaybackController.TuneEligibility(station, a.Id, Guest));
        var playlist = station with { Anchor = new(a, "List", "playlist:local", "local", "PLfixture") };
        TestAssert.Equal(RadioTuneState.Ready, PlaybackController.TuneEligibility(playlist, a.Id, Guest));
        var foreignStyle = station with { ActiveFilters = [filter with { Code = "station-only" }] };
        TestAssert.Equal(RadioTuneState.StationOnlyStyle, PlaybackController.TuneEligibility(foreignStyle, b.Id, Guest));
        var plan = PlaybackController.BuildRadioTunePlan(station, b);
        TestAssert.Equal(station.StationId, plan.StationId);
        TestAssert.Equal(station.Owner, plan.Owner);
        TestAssert.True(ReferenceEquals(b, plan.Anchor.SeedTrack));
        TestAssert.True(plan.ActiveFilters.SequenceEqual(station.ActiveFilters));
        TestAssert.Null(plan.ContinuationToken);
        TestAssert.Equal(0, plan.ServerChips.Count);
        TestAssert.Equal(0, plan.UsedReseedVideoIds.Count);
        TestAssert.True(PlaybackController.ConfirmsTuneStyles(plan, plan.ActivePlaylistId));
        TestAssert.False(PlaybackController.ConfirmsTuneStyles(plan, null));
        TestAssert.False(PlaybackController.ConfirmsTuneStyles(plan, "unknown"));
        TestAssert.False(PlaybackController.ConfirmsTuneStyles(plan, a.GetRawId()));
        TestAssert.False(PlaybackController.ConfirmsTuneStyles(plan, YtmRadioPlaylistIdBuilder.Build(a.GetRawId(), null, [filter])));
        TestAssert.False(PlaybackController.ConfirmsTuneStyles(plan, plan.Anchor.BasePlaylistId));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: preserving a clicked automatic row never promotes it, duplicates it, or drops manual/history", Group = TestGroups.Playlists)]
    public static Task TestStrictRowRetentionAsync()
    {
        var played = Track(10);
        var current = Track(11);
        var old = Track(12);
        var picked = Track(13);
        var manual = Track(14);
        var fresh = Track(15);
        var blocked = Track(16);
        List<TrackInfo> queue = [played, current, old, picked, manual];
        HashSet<TrackInfo> auto = new(ReferenceEqualityComparer.Instance) { current, old, picked };
        TestAssert.False(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, auto, [],
            [Track(13), blocked], false, false, [blocked.Id], strictReplace: true, preserveSeedOccurrence: picked));
        TestAssert.True(queue.SequenceEqual([played, current, old, picked, manual]));
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, auto, [],
            [Track(13), blocked, fresh], false, false, [blocked.Id], strictReplace: true, preserveSeedOccurrence: picked));
        TestAssert.True(queue.SequenceEqual([played, current, fresh, picked, manual]));
        TestAssert.True(ReferenceEquals(queue[3], picked));
        TestAssert.True(auto.SetEquals([current, fresh, picked]));
        return Task.CompletedTask;
    }
}
