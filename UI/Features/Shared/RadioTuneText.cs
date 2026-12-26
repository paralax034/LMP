namespace LMP.UI.Features.Shared;

internal static class RadioTuneText
{
    internal static string HintKey(RadioTuneState state) => state switch
    {
        RadioTuneState.AlreadySeed => "Radio_TuneAlready",
        RadioTuneState.StationOnlyStyle => "Radio_TuneStyleUnavailable",
        RadioTuneState.Ready => "Radio_TuneHint",
        _ => "Radio_TuneUnavailable"
    };
}
