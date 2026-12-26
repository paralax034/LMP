using System.Collections.Frozen;
using LMP.Core.Youtube.Videos;

namespace LMP.Core.Youtube.Music;

/// <summary>
/// Canonical ordering of YouTube Music <c>RDAT</c> radio filter axes:
/// <c>e &lt; n &lt; h &lt; {G, g} &lt; m &lt; d &lt; {l, u} &lt; p &lt; i &lt; o &lt; r &lt; {k, O}</c>.
/// </summary>
public enum YtmFilterAxis : byte
{
    Energy = 0,
    Vocals = 1,
    Polarity = 2,
    MicroGenre = 3,
    Genre = 4,
    Mood = 5,
    Era = 6,
    Language = 7,
    Duration = 8,
    Popularity = 9,
    Familiarity = 10,
    Media = 11,
    Variety = 12,
    Version = 13,
    Concert = 14,
    Hidden = 15
}

/// <summary>A single parsed or cataloged YouTube Music <c>RDAT</c> filter modifier.</summary>
public readonly record struct YtmFilterToken(
    YtmFilterAxis Axis,
    string Code,
    bool RequiresAuth,
    string? LocalizationKey,
    string? FallbackLabel);

/// <summary>A chip displayed in the radio style strip (either server-issued or built-in).</summary>
public sealed record YtmRadioChip(
    string Key,
    YtmFilterToken? Token,
    string? ServerLabel,
    string? RawPlaylistId,
    bool IsDefaultAll,
    bool IsFromServer,
    bool IsSelected = false);

/// <summary>Request payload for <c>POST /youtubei/v1/next</c> radio loading.</summary>
public sealed record YtmRadioRequest(
    string? SeedVideoId,
    string PlaylistId,
    string? Params = null);

/// <summary>Flat parsed page returned from YouTube Music radio <c>next</c> or continuation.</summary>
public sealed record YtmRadioPage(
    List<TrackInfo> Tracks,
    string? ContinuationToken,
    IReadOnlyList<YtmRadioChip> Chips,
    string? ResolvedPlaylistId,
    bool IsInfinite,
    bool IsFallbackQueue);

/// <summary>
/// AOT-safe catalog, conflict resolver, and <c>RDAT</c> playlistId builder/parser for YouTube Music Radio.
/// </summary>
public static class YtmRadioFilterCatalog
{
    public const int MaxActiveFilters = 3;

    private static readonly FrozenDictionary<string, YtmFilterToken> KnownTokens = BuildCatalog();

    private static readonly YtmFilterToken[] StartMenuTokens =
    [
        KnownTokens["iX"],
        KnownTokens["iY"],
        KnownTokens["pY"],
        KnownTokens["pX"],
        KnownTokens["eY"],
        KnownTokens["eX"],
        KnownTokens["nX"],
        KnownTokens["dX"]
    ];

    /// <summary>Ordered quick-start choices shared by every radio menu and the full chip strip.</summary>
    internal static ReadOnlySpan<YtmFilterToken> StartMenu => StartMenuTokens;

    private static readonly YtmFilterToken[] AdditionalBaseTokens =
    [
        KnownTokens["kZ"],
        KnownTokens["kX"],
        KnownTokens["nY"],
        KnownTokens["mX"],
        KnownTokens["mY"],
        KnownTokens["mZ"],
        KnownTokens["ma"],
        KnownTokens["mb"],
        KnownTokens["mc"],
        KnownTokens["md"],
        KnownTokens["me"],
        KnownTokens["mf"],
        KnownTokens["hY"],
        KnownTokens["hX"],
        KnownTokens["kY"],
        KnownTokens["rZ"],
        KnownTokens["rX"],
        KnownTokens["iZ"],
        KnownTokens["ld"],
        KnownTokens["lX"],
        KnownTokens["uX"],
        KnownTokens["uY"],
        KnownTokens["gi"],
        KnownTokens["gr"],
        KnownTokens["gFX"],
        KnownTokens["g9X"],
        KnownTokens["g6X"],
        KnownTokens["gX"],
        KnownTokens["gBX"],
        KnownTokens["gy"],
        KnownTokens["gf"],
        KnownTokens["gb"],
        KnownTokens["gj"],
        KnownTokens["gx"],
        KnownTokens["gCX"],
        KnownTokens["OX"]
    ];

    public static YtmRadioChip DefaultAllChip { get; } = new(
        Key: "all",
        Token: null,
        ServerLabel: null,
        RawPlaylistId: null,
        IsDefaultAll: true,
        IsFromServer: false);

    internal static IEnumerable<YtmFilterToken> Catalog => KnownTokens.Values;

    /// <summary>All radio menus use a null parameter for the default mix. Reject stale or unavailable options.</summary>
    internal static bool TryResolveMenuFilter(string? code, bool authenticated, out YtmFilterToken? filter)
    {
        filter = null;
        if (code == null) return true;
        if (!TryGetKnown(code, out var token) || token.Axis == YtmFilterAxis.Hidden ||
            (token.RequiresAuth && !authenticated)) return false;
        filter = token;
        return true;
    }

    public static bool TryGetKnown(string code, out YtmFilterToken token) =>
        KnownTokens.TryGetValue(code, out token);

    /// <summary>
    /// Returns the conflict group for an axis.
    /// Untested pairs (<c>{Language, Duration}</c> and <c>{Version, Concert}</c>) share a group so
    /// selecting one cleanly replaces the other; commutative <c>{MicroGenre, Genre}</c> stay distinct.
    /// </summary>
    public static byte GetConflictGroup(YtmFilterAxis axis) => axis switch
    {
        YtmFilterAxis.Language or YtmFilterAxis.Duration => (byte)YtmFilterAxis.Language,
        YtmFilterAxis.Version or YtmFilterAxis.Concert => (byte)YtmFilterAxis.Version,
        _ => (byte)axis
    };

    /// <summary>Index of the selected style an unselected chip would displace, or -1 to add/remove.</summary>
    internal static int PreviewReplacement(IReadOnlyList<YtmFilterToken> current, YtmFilterToken clicked)
    {
        if (clicked.Axis == YtmFilterAxis.Hidden) return -1;
        int conflict = -1;
        for (int i = 0; i < current.Count; i++)
        {
            if (current[i].Code == clicked.Code) return -1;
            if (GetConflictGroup(current[i].Axis) == GetConflictGroup(clicked.Axis)) conflict = i;
        }
        return conflict >= 0 ? conflict : current.Count >= MaxActiveFilters ? 0 : -1;
    }

    /// <summary>
    /// Applies a chip toggle while preserving selection order (oldest first for FIFO eviction),
    /// replacing conflicting axes, and bounding the active set to <paramref name="maxFilters"/>.
    /// </summary>
    public static List<YtmFilterToken> ApplyToggle(
        IReadOnlyList<YtmFilterToken> current,
        YtmFilterToken clicked,
        int maxFilters = MaxActiveFilters)
    {
        if (clicked.Axis == YtmFilterAxis.Hidden)
            return [.. current];
        if (maxFilters <= 0)
            return [];

        var next = new List<YtmFilterToken>(Math.Min(current.Count + 1, maxFilters + 1));
        bool removedSame = false;
        byte clickedGroup = GetConflictGroup(clicked.Axis);

        for (int i = 0; i < current.Count; i++)
        {
            var existing = current[i];
            if (string.Equals(existing.Code, clicked.Code, StringComparison.Ordinal))
            {
                removedSame = true;
                continue;
            }

            if (GetConflictGroup(existing.Axis) == clickedGroup)
                continue;

            next.Add(existing);
        }

        if (removedSame)
            return next;

        while (next.Count >= maxFilters)
            next.RemoveAt(0);

        next.Add(clicked);
        return next;
    }

    /// <summary>
    /// Builds a deduplicated display strip: <c>All</c> first, then track-contextual server chips
    /// (filtering out hidden/unlabeled and auth-only entries for guests), then core LMP axes.
    /// </summary>
    public static List<YtmRadioChip> MergeDisplayChips(
        IReadOnlyList<YtmRadioChip> serverChips,
        bool isAuthenticated,
        IReadOnlyList<YtmFilterToken>? activeFilters = null,
        IReadOnlyList<YtmFilterToken>? pendingFilters = null)
    {
        var result = new List<YtmRadioChip>(1 + serverChips.Count + StartMenuTokens.Length + AdditionalBaseTokens.Length)
        {
            DefaultAllChip
        };

        var seenCodes = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < serverChips.Count; i++)
        {
            var chip = serverChips[i];
            if (chip.IsDefaultAll) continue;

            if (chip.Token is not { } token) continue;
            if (token.Axis == YtmFilterAxis.Hidden) continue;
            if (token.RequiresAuth && !isAuthenticated) continue;
            if (token.LocalizationKey == null && string.IsNullOrWhiteSpace(chip.ServerLabel)) continue;
            if (!seenCodes.Add(token.Code)) continue;

            result.Add(chip);
        }

        AddVisibleTokens(StartMenuTokens);
        AddVisibleTokens(AdditionalBaseTokens);
        AddVisibleTokens(activeFilters);
        AddVisibleTokens(pendingFilters);
        return result;

        void AddVisibleTokens(IReadOnlyList<YtmFilterToken>? tokens)
        {
            if (tokens == null) return;
            foreach (var token in tokens)
            {
                if (token.Axis == YtmFilterAxis.Hidden || (token.RequiresAuth && !isAuthenticated) ||
                    (token.LocalizationKey == null && string.IsNullOrWhiteSpace(token.FallbackLabel)) ||
                    !seenCodes.Add(token.Code)) continue;
                result.Add(new(token.Code, token, token.FallbackLabel, null, IsDefaultAll: false, IsFromServer: false));
            }
        }
    }

    /// <summary>
    /// Resolves a parsed raw token code into a <see cref="YtmFilterToken"/>,
    /// supporting all 146 known tokens, dynamic <c>G&lt;mid&gt;E</c> microgenres, and hidden codes.
    /// </summary>
    public static bool TryResolveToken(string code, out YtmFilterToken token)
    {
        if (KnownTokens.TryGetValue(code, out token))
            return true;

        if (code.Length > 0 && code[0] == 'G')
        {
            if (code.Length < 3 || code[^1] != 'E') return false;
            foreach (char c in code.AsSpan(1, code.Length - 2))
                if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'z') or '_' or '-')) return false;

            token = new YtmFilterToken(YtmFilterAxis.MicroGenre, code, RequiresAuth: false, LocalizationKey: null, FallbackLabel: null);
            return true;
        }

        if (code.Length is 2 or 3 && TryMapAxis(code[0], out var axis))
        {
            token = new YtmFilterToken(axis, code, RequiresAuth: false, LocalizationKey: null, FallbackLabel: null);
            return true;
        }

        token = default;
        return false;
    }

    internal static bool TryMapAxis(char prefix, out YtmFilterAxis axis)
    {
        switch (prefix)
        {
            case 'e': axis = YtmFilterAxis.Energy; return true;
            case 'n': axis = YtmFilterAxis.Vocals; return true;
            case 'h': axis = YtmFilterAxis.Polarity; return true;
            case 'G': axis = YtmFilterAxis.MicroGenre; return true;
            case 'g': axis = YtmFilterAxis.Genre; return true;
            case 'm': axis = YtmFilterAxis.Mood; return true;
            case 'd': axis = YtmFilterAxis.Era; return true;
            case 'l': axis = YtmFilterAxis.Language; return true;
            case 'u': axis = YtmFilterAxis.Duration; return true;
            case 'p': axis = YtmFilterAxis.Popularity; return true;
            case 'i': axis = YtmFilterAxis.Familiarity; return true;
            case 'o': axis = YtmFilterAxis.Media; return true;
            case 'r': axis = YtmFilterAxis.Variety; return true;
            case 'k': axis = YtmFilterAxis.Version; return true;
            case 'O': axis = YtmFilterAxis.Concert; return true;
            case 't': axis = YtmFilterAxis.Hidden; return true;
            default: axis = YtmFilterAxis.Hidden; return false;
        }
    }

    private static FrozenDictionary<string, YtmFilterToken> BuildCatalog()
    {
        var map = new Dictionary<string, YtmFilterToken>(160, StringComparer.Ordinal);

        void Add(string code, YtmFilterAxis axis, string l10nKey, string fallback, bool auth = false) =>
            map.Add(code, new YtmFilterToken(axis, code, auth, l10nKey, fallback));

        // Energy (e*)
        Add("eX", YtmFilterAxis.Energy, "Radio_Chip_LowEnergy", "Low-energy");
        Add("eY", YtmFilterAxis.Energy, "Radio_Chip_HighEnergy", "High-energy");

        // Vocals (n*)
        Add("nX", YtmFilterAxis.Vocals, "Radio_Chip_Instrumental", "Instrumental");
        Add("nY", YtmFilterAxis.Vocals, "Radio_Chip_WithWords", "With words");

        // Mood polarity (h*)
        Add("hX", YtmFilterAxis.Polarity, "Radio_Chip_BadMood", "Bad mood");
        Add("hY", YtmFilterAxis.Polarity, "Radio_Chip_GoodMood", "Good mood");

        // Genres (g*, 46 labeled)
        Add("gX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Alternative", "Alternative");
        Add("gY", YtmFilterAxis.Genre, "Radio_Chip_Genre_Axe", "Axé");
        Add("gb", YtmFilterAxis.Genre, "Radio_Chip_Genre_Blues", "Blues");
        Add("gc", YtmFilterAxis.Genre, "Radio_Chip_Genre_Cantopop", "Cantopop");
        Add("gd", YtmFilterAxis.Genre, "Radio_Chip_Genre_Children", "Children's music");
        Add("ge", YtmFilterAxis.Genre, "Radio_Chip_Genre_Christian", "Christian music");
        Add("gf", YtmFilterAxis.Genre, "Radio_Chip_Genre_Classical", "Classical");
        Add("gg", YtmFilterAxis.Genre, "Radio_Chip_Genre_Comedy", "Comedy");
        Add("gh", YtmFilterAxis.Genre, "Radio_Chip_Genre_Country", "Country");
        Add("gi", YtmFilterAxis.Genre, "Radio_Chip_Genre_Electronic", "Electronic");
        Add("gj", YtmFilterAxis.Genre, "Radio_Chip_Genre_Folk", "Folk");
        Add("gk", YtmFilterAxis.Genre, "Radio_Chip_Genre_Forro", "Forró");
        Add("gl", YtmFilterAxis.Genre, "Radio_Chip_Genre_FrenchVarieties", "French varieties");
        Add("gm", YtmFilterAxis.Genre, "Radio_Chip_Genre_FunkCarioca", "Funk carioca");
        Add("gn", YtmFilterAxis.Genre, "Radio_Chip_Genre_Ghazal", "Ghazal");
        Add("go", YtmFilterAxis.Genre, "Radio_Chip_Genre_Gospel", "Gospel");
        Add("gp", YtmFilterAxis.Genre, "Radio_Chip_Genre_Gujarati", "Gujarati");
        Add("gq", YtmFilterAxis.Genre, "Radio_Chip_Genre_Hindi", "Hindi");
        Add("gr", YtmFilterAxis.Genre, "Radio_Chip_Genre_HipHop", "Hip hop");
        Add("gs", YtmFilterAxis.Genre, "Radio_Chip_Genre_Christmas", "Christmas music");
        Add("gu", YtmFilterAxis.Genre, "Radio_Chip_Genre_IndianDevotional", "Indian devotional");
        Add("gv", YtmFilterAxis.Genre, "Radio_Chip_Genre_IndianOther", "Indian other languages");
        Add("gx", YtmFilterAxis.Genre, "Radio_Chip_Genre_JPop", "J-pop");
        Add("gy", YtmFilterAxis.Genre, "Radio_Chip_Genre_Jazz", "Jazz");
        Add("g-", YtmFilterAxis.Genre, "Radio_Chip_Genre_KoreanBallads", "Korean ballads");
        Add("g0X", YtmFilterAxis.Genre, "Radio_Chip_Genre_KoreanDance", "Korean dance");
        Add("g1X", YtmFilterAxis.Genre, "Radio_Chip_Genre_Trot", "Trot");
        Add("g2X", YtmFilterAxis.Genre, "Radio_Chip_Genre_LatinPop", "Latin pop");
        Add("g3X", YtmFilterAxis.Genre, "Radio_Chip_Genre_Reggaeton", "Reggaeton");
        Add("g4X", YtmFilterAxis.Genre, "Radio_Chip_Genre_Malayalam", "Malayalam");
        Add("g6X", YtmFilterAxis.Genre, "Radio_Chip_Genre_Metal", "Metal");
        Add("g7X", YtmFilterAxis.Genre, "Radio_Chip_Genre_Mpb", "MPB");
        Add("g8X", YtmFilterAxis.Genre, "Radio_Chip_Genre_Salsa", "Salsa & tropical");
        Add("g9X", YtmFilterAxis.Genre, "Radio_Chip_Genre_Pop", "Pop");
        Add("gAX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Punjabi", "Punjabi");
        Add("gBX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Rnb", "R&B");
        Add("gCX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Reggae", "Reggae");
        Add("gDX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Brazil", "Music of Brazil");
        Add("gEX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Mexico", "Music of Mexico");
        Add("gFX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Rock", "Rock");
        Add("gGX", YtmFilterAxis.Genre, "Radio_Chip_Genre_RumbaFlamenca", "Rumba flamenca");
        Add("gHX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Samba", "Samba");
        Add("gIX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Schlager", "Schlager music");
        Add("gKX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Soundtracks", "Soundtracks");
        Add("gLX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Tamil", "Tamil");
        Add("gMX", YtmFilterAxis.Genre, "Radio_Chip_Genre_Telugu", "Telugu");

        // Mood / Activity (m*)
        Add("mX", YtmFilterAxis.Mood, "Radio_Chip_Chill", "Chill");
        Add("mY", YtmFilterAxis.Mood, "Radio_Chip_PumpUp", "Pump-up");
        Add("mZ", YtmFilterAxis.Mood, "Radio_Chip_Workout", "Workout");
        Add("ma", YtmFilterAxis.Mood, "Radio_Chip_Focus", "Focus");
        Add("mb", YtmFilterAxis.Mood, "Radio_Chip_Upbeat", "Upbeat");
        Add("mc", YtmFilterAxis.Mood, "Radio_Chip_Downbeat", "Downbeat");
        Add("md", YtmFilterAxis.Mood, "Radio_Chip_Romance", "Romance");
        Add("me", YtmFilterAxis.Mood, "Radio_Chip_Party", "Party");
        Add("mf", YtmFilterAxis.Mood, "Radio_Chip_Sleep", "Sleep");

        // Era / Dates (d*, 40 labeled)
        Add("dX", YtmFilterAxis.Era, "Radio_Chip_NewReleases", "New releases");
        Add("dY", YtmFilterAxis.Era, "Radio_Chip_Era_Pre1950", "Pre-1950");
        Add("dZ", YtmFilterAxis.Era, "Radio_Chip_Era_Pre1960", "Pre-1960");
        Add("da", YtmFilterAxis.Era, "Radio_Chip_Era_Pre1970", "Pre-1970");
        Add("db", YtmFilterAxis.Era, "Radio_Chip_Era_Pre1980", "Pre-1980");
        Add("dc", YtmFilterAxis.Era, "Radio_Chip_Era_Pre1990", "Pre-1990");
        Add("dd", YtmFilterAxis.Era, "Radio_Chip_Era_Pre1995", "Pre-1995");
        Add("de", YtmFilterAxis.Era, "Radio_Chip_Era_Pre2000", "Pre-2000");
        Add("df", YtmFilterAxis.Era, "Radio_Chip_Era_Pre2005", "Pre-2005");
        Add("dg", YtmFilterAxis.Era, "Radio_Chip_Era_Pre2010", "Pre-2010");
        Add("dh", YtmFilterAxis.Era, "Radio_Chip_Era_Pre2015", "Pre-2015");
        Add("di", YtmFilterAxis.Era, "Radio_Chip_Era_Post1950", "Post-1950");
        Add("dj", YtmFilterAxis.Era, "Radio_Chip_Era_Post1960", "Post-1960");
        Add("dk", YtmFilterAxis.Era, "Radio_Chip_Era_Post1970", "Post-1970");
        Add("dl", YtmFilterAxis.Era, "Radio_Chip_Era_Post1980", "Post-1980");
        Add("dm", YtmFilterAxis.Era, "Radio_Chip_Era_Post1990", "Post-1990");
        Add("dn", YtmFilterAxis.Era, "Radio_Chip_Era_Post1995", "Post-1995");
        Add("do", YtmFilterAxis.Era, "Radio_Chip_Era_Post2000", "Post-2000");
        Add("dp", YtmFilterAxis.Era, "Radio_Chip_Era_Post2005", "Post-2005");
        Add("dq", YtmFilterAxis.Era, "Radio_Chip_Era_Post2010", "Post-2010");
        Add("dr", YtmFilterAxis.Era, "Radio_Chip_Era_Post2015", "Post-2015");
        Add("dt", YtmFilterAxis.Era, "Radio_Chip_Era_1920s", "1920s");
        Add("du", YtmFilterAxis.Era, "Radio_Chip_Era_1930s", "1930s");
        Add("dv", YtmFilterAxis.Era, "Radio_Chip_Era_1940s", "1940s");
        Add("dw", YtmFilterAxis.Era, "Radio_Chip_Era_1950s", "1950s");
        Add("dx", YtmFilterAxis.Era, "Radio_Chip_Era_1960s", "1960s");
        Add("dy", YtmFilterAxis.Era, "Radio_Chip_Era_1970s", "1970s");
        Add("dz", YtmFilterAxis.Era, "Radio_Chip_Era_1980s", "1980s");
        Add("d_", YtmFilterAxis.Era, "Radio_Chip_Era_1990s", "1990s");
        Add("d-", YtmFilterAxis.Era, "Radio_Chip_Era_2000s", "2000s");
        Add("d0X", YtmFilterAxis.Era, "Radio_Chip_Era_2010s", "2010s");
        Add("d1X", YtmFilterAxis.Era, "Radio_Chip_Era_2020s", "2020s");
        Add("d0Y", YtmFilterAxis.Era, "Radio_Chip_Year_1924", "1924");
        Add("d1Y", YtmFilterAxis.Era, "Radio_Chip_Year_1925", "1925");
        Add("d2X", YtmFilterAxis.Era, "Radio_Chip_Year_2021", "2021");
        Add("d3X", YtmFilterAxis.Era, "Radio_Chip_Year_2022", "2022");
        Add("d4X", YtmFilterAxis.Era, "Radio_Chip_Year_2023", "2023");
        Add("d5X", YtmFilterAxis.Era, "Radio_Chip_Year_2024", "2024");
        Add("d6X", YtmFilterAxis.Era, "Radio_Chip_Year_2025", "2025");
        Add("d7X", YtmFilterAxis.Era, "Radio_Chip_Year_2026", "2026");

        // Language (l*, 30 labeled)
        Add("lX", YtmFilterAxis.Language, "Radio_Chip_Lang_English", "English");
        Add("lY", YtmFilterAxis.Language, "Radio_Chip_Lang_Spanish", "Spanish");
        Add("lZ", YtmFilterAxis.Language, "Radio_Chip_Lang_German", "German");
        Add("la", YtmFilterAxis.Language, "Radio_Chip_Lang_French", "French");
        Add("lb", YtmFilterAxis.Language, "Radio_Chip_Lang_Italian", "Italian");
        Add("lc", YtmFilterAxis.Language, "Radio_Chip_Lang_Portuguese", "Portuguese");
        Add("ld", YtmFilterAxis.Language, "Radio_Chip_Lang_Russian", "Russian");
        Add("le", YtmFilterAxis.Language, "Radio_Chip_Lang_Japanese", "Japanese");
        Add("lf", YtmFilterAxis.Language, "Radio_Chip_Lang_Turkish", "Turkish");
        Add("lg", YtmFilterAxis.Language, "Radio_Chip_Lang_Arabic", "Arabic");
        Add("lh", YtmFilterAxis.Language, "Radio_Chip_Lang_Swedish", "Swedish");
        Add("li", YtmFilterAxis.Language, "Radio_Chip_Lang_Hindi", "Hindi");
        Add("lj", YtmFilterAxis.Language, "Radio_Chip_Lang_Chinese", "Chinese");
        Add("lk", YtmFilterAxis.Language, "Radio_Chip_Lang_Dutch", "Dutch");
        Add("ll", YtmFilterAxis.Language, "Radio_Chip_Lang_Finnish", "Finnish");
        Add("lm", YtmFilterAxis.Language, "Radio_Chip_Lang_Polish", "Polish");
        Add("ln", YtmFilterAxis.Language, "Radio_Chip_Lang_Latin", "Latin");
        Add("lo", YtmFilterAxis.Language, "Radio_Chip_Lang_Korean", "Korean");
        Add("lp", YtmFilterAxis.Language, "Radio_Chip_Lang_Indonesian", "Indonesian");
        Add("lq", YtmFilterAxis.Language, "Radio_Chip_Lang_Greek", "Greek");
        Add("lr", YtmFilterAxis.Language, "Radio_Chip_Lang_Norwegian", "Norwegian");
        Add("ls", YtmFilterAxis.Language, "Radio_Chip_Lang_Danish", "Danish");
        Add("lu", YtmFilterAxis.Language, "Radio_Chip_Lang_Catalan", "Catalan");
        Add("lv", YtmFilterAxis.Language, "Radio_Chip_Lang_Hungarian", "Hungarian");
        Add("lw", YtmFilterAxis.Language, "Radio_Chip_Lang_Punjabi", "Punjabi");
        Add("lx", YtmFilterAxis.Language, "Radio_Chip_Lang_Czech", "Czech");
        Add("ly", YtmFilterAxis.Language, "Radio_Chip_Lang_Bengali", "Bengali");
        Add("lz", YtmFilterAxis.Language, "Radio_Chip_Lang_Vietnamese", "Vietnamese");
        Add("l_", YtmFilterAxis.Language, "Radio_Chip_Lang_Romanian", "Romanian");
        Add("l-", YtmFilterAxis.Language, "Radio_Chip_Lang_Icelandic", "Icelandic");

        // Duration (u*)
        Add("uX", YtmFilterAxis.Duration, "Radio_Chip_ShortSongs", "Short songs");
        Add("uY", YtmFilterAxis.Duration, "Radio_Chip_LongSongs", "Long songs");

        // Popularity (p*)
        Add("pX", YtmFilterAxis.Popularity, "Radio_Chip_DeepCuts", "Deep cuts");
        Add("pY", YtmFilterAxis.Popularity, "Radio_Chip_Popular", "Popular");

        // Familiarity (i*)
        Add("iX", YtmFilterAxis.Familiarity, "Radio_Chip_Discover", "Discover");
        Add("iY", YtmFilterAxis.Familiarity, "Radio_Chip_Familiar", "Familiar", auth: true);
        Add("iZ", YtmFilterAxis.Familiarity, "Radio_Chip_RecentlyPlayed", "Recently played", auth: true);

        // Media / Source (o*)
        Add("oX", YtmFilterAxis.Media, "Radio_Chip_MusicVideos", "Music videos");
        Add("oY", YtmFilterAxis.Media, "Radio_Chip_Samples", "Samples");

        // Variety (r*)
        Add("rX", YtmFilterAxis.Variety, "Radio_Chip_LowVariety", "Low variety");
        Add("rZ", YtmFilterAxis.Variety, "Radio_Chip_HighVariety", "High variety");

        // Version (k*)
        Add("kX", YtmFilterAxis.Version, "Radio_Chip_Covers", "Covers");
        Add("kY", YtmFilterAxis.Version, "Radio_Chip_Live", "Live");
        Add("kZ", YtmFilterAxis.Version, "Radio_Chip_Remix", "Remix");

        // Concerts (O*)
        Add("OX", YtmFilterAxis.Concert, "Radio_Chip_Concerts", "Concerts");

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

/// <summary>
/// Deterministic builder and zero-allocation span parser for YouTube Music <c>RDAMVM</c>,
/// <c>RDAMPL</c>, and <c>RDAT</c> radio playlist identifiers.
/// </summary>
public static class YtmRadioPlaylistIdBuilder
{
    public const string TrackMixPrefix = "RDAMVM";
    public const string PlaylistMixPrefix = "RDAMPL";
    public const string FilteredMixPrefix = "RDAT";

    public static string Build(
        string? seedVideoId,
        string? basePlaylistId,
        ReadOnlySpan<YtmFilterToken> activeFilters)
    {
        if (activeFilters.IsEmpty)
        {
            if (!string.IsNullOrEmpty(basePlaylistId))
                return basePlaylistId;

            return string.IsNullOrEmpty(seedVideoId)
                ? string.Empty
                : string.Concat(TrackMixPrefix, seedVideoId);
        }

        int count = activeFilters.Length;
        var sorted = new YtmFilterToken[count];
        for (int i = 0; i < count; i++)
            sorted[i] = activeFilters[i];

        // Stable insertion sort by canonical axis order.
        for (int i = 1; i < count; i++)
        {
            var key = sorted[i];
            int j = i - 1;
            while (j >= 0 && sorted[j].Axis > key.Axis)
            {
                sorted[j + 1] = sorted[j];
                j--;
            }
            sorted[j + 1] = key;
        }

        int totalLen = FilteredMixPrefix.Length;
        int uniqueCount = 0;
        for (int i = 0; i < count; i++)
        {
            if (uniqueCount > 0 && string.Equals(sorted[uniqueCount - 1].Code, sorted[i].Code, StringComparison.Ordinal))
                continue;

            sorted[uniqueCount++] = sorted[i];
            totalLen += sorted[i].Code.Length;
        }

        bool hasSeed = !string.IsNullOrEmpty(seedVideoId);
        if (hasSeed)
            totalLen += 1 + seedVideoId!.Length;

        return string.Create(totalLen, (sorted, uniqueCount, seedVideoId, hasSeed), static (span, state) =>
        {
            var (tokens, len, seed, appendSeed) = state;
            int pos = 0;
            FilteredMixPrefix.AsSpan().CopyTo(span[pos..]);
            pos += FilteredMixPrefix.Length;

            for (int i = 0; i < len; i++)
            {
                var code = tokens[i].Code.AsSpan();
                code.CopyTo(span[pos..]);
                pos += code.Length;
            }

            if (appendSeed)
            {
                span[pos++] = 'v';
                seed!.AsSpan().CopyTo(span[pos..]);
            }
        });
    }

    internal static bool MatchesResolvedFilters(string requestedId, string? resolvedId)
    {
        if (!requestedId.StartsWith(FilteredMixPrefix, StringComparison.Ordinal) ||
            string.IsNullOrEmpty(resolvedId) || requestedId == resolvedId) return true;

        if (resolvedId.StartsWith(TrackMixPrefix, StringComparison.Ordinal) ||
            resolvedId.StartsWith(PlaylistMixPrefix, StringComparison.Ordinal)) return false;

        // Missing or unrecognized metadata is not proof of fallback. A parseable RDAT
        // may reorder modifiers or add server-only ones; the user filters must still match.
        List<YtmFilterToken> resolved = [];
        if (!TryParseRdatTokens(resolvedId, resolved)) return true;
        List<YtmFilterToken> requested = [];
        return !TryParseRdatTokens(requestedId, requested) || requested.Where(IsUserFilter).Select(t => t.Code)
            .ToHashSet(StringComparer.Ordinal).SetEquals(resolved.Where(IsUserFilter).Select(t => t.Code));

        static bool IsUserFilter(YtmFilterToken token) => token.Axis != YtmFilterAxis.Hidden;
    }

    public static bool TryParseRdatTokens(
        ReadOnlySpan<char> playlistId,
        List<YtmFilterToken> output) =>
        TryParseRdatTokens(playlistId, output, out _);

    public static bool TryParseRdatTokens(
        ReadOnlySpan<char> playlistId,
        List<YtmFilterToken> output,
        out string? seedVideoId)
    {
        output.Clear();
        seedVideoId = null;

        if (playlistId.Length <= FilteredMixPrefix.Length
            || !playlistId.StartsWith(FilteredMixPrefix.AsSpan(), StringComparison.Ordinal))
        {
            return false;
        }

        var mods = playlistId[FilteredMixPrefix.Length..];

        // Peel trailing 'v' + 11-char videoId from the end so 'v' inside dv/gv/lv/G...E is never misread.
        if (mods.Length >= 14 && mods[^12] == 'v' && VideoId.IsValid(mods[^11..]) &&
            TryParseModifiers(mods[..^12], output))
        {
            seedVideoId = new string(mods[^11..]);
            return true;
        }

        // A video-ID-shaped suffix can also occur inside a standalone microgenre token.
        return TryParseModifiers(mods, output);
    }

    private static bool TryParseModifiers(ReadOnlySpan<char> mods, List<YtmFilterToken> output)
    {
        int pos = 0;
        while (pos < mods.Length)
        {
            char prefix = mods[pos];
            if (prefix == 'G')
            {
                int endOffset = mods[(pos + 1)..].IndexOf('E');
                if (endOffset < 1)
                    break;

                int tokenLen = endOffset + 2;
                var code = new string(mods.Slice(pos, tokenLen));
                if (!YtmRadioFilterCatalog.TryResolveToken(code, out var micro))
                    break;

                output.Add(micro);
                pos += tokenLen;
                continue;
            }

            if (!YtmRadioFilterCatalog.TryMapAxis(prefix, out _))
                break;

            if (pos + 1 >= mods.Length)
                break;

            char c1 = mods[pos + 1];
            int length;
            if (c1 is (>= '0' and <= '9') or (>= 'A' and <= 'W'))
            {
                if (pos + 2 >= mods.Length || mods[pos + 2] is not ('X' or 'Y' or 'Z'))
                    break;
                length = 3;
            }
            else if (IsSingleCharTokenValue(c1))
            {
                length = 2;
            }
            else
                break;

            var tokenCode = new string(mods.Slice(pos, length));
            if (!YtmRadioFilterCatalog.TryResolveToken(tokenCode, out var token))
                break;

            output.Add(token);
            pos += length;
        }

        if (pos == mods.Length && output.Count != 0) return true;
        output.Clear();
        return false;
    }

    private static bool IsSingleCharTokenValue(char c) =>
        c is 'X' or 'Y' or 'Z' or (>= 'a' and <= 'z') or '_' or '-';
}