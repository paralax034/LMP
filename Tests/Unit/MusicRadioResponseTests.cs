using LMP.Core.Youtube.Bridge;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class MusicRadioResponseTests
{
    [TestMethod(TestCategory.Unit, "YTM Radio parser: queue shell must not mask tracks in playlistPanelContinuation", Group = TestGroups.Playlists)]
    public static Task TestRadioQueueShellAsync()
    {
        const string json = """
            {
              "contents":{"singleColumnMusicWatchNextResultsRenderer":{"tabbedRenderer":{"watchNextTabbedResultsRenderer":{
                "tabs":[{"tabRenderer":{"content":{"musicQueueRenderer":{}}}}]
              }}}},
              "continuationContents":{"playlistPanelContinuation":{
                "playlistId":"RDAMVMfEDDkyMFhJM","isInfinite":true,
                "contents":[{"playlistPanelVideoRenderer":{
                  "videoId":"fEDDkyMFhJM","title":{"runs":[{"text":"Next track"}]},
                  "longBylineText":{"runs":[{"text":"Artist"}]},"lengthText":{"runs":[{"text":"3:20"}]}
                }}],
                "continuations":[{"nextRadioContinuationData":{"continuation":"next-page"}}]
              }}
            }
            """;
        var page = MusicRadioResponse.Parse(json);
        TestAssert.Equal("Next track", page.Tracks.Single().Title);
        TestAssert.Equal("next-page", page.ContinuationToken);
        TestAssert.False(page.IsFallbackQueue);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio parser: continuation exposes new suggestions relative to the current genre", Group = TestGroups.Playlists)]
    public static Task TestContinuationStyleChipsAsync()
    {
        const string json = """
            {"continuationContents":{"playlistPanelContinuation":{"playlistId":"RDATGrockE","contents":[],
              "subHeaderChipCloud":{"chipCloudRenderer":{"chips":[
                {"chipCloudChipRenderer":{"text":{"simpleText":"Live"},
                  "navigationEndpoint":{"watchEndpoint":{"playlistId":"RDATGrockEkY"}}}}
              ]}}
            }}}
            """;
        TestAssert.Equal("kY", MusicRadioResponse.Parse(json).Chips.Single().Key);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio parser: a reset-only cloud does not hide nested suggestions", Group = TestGroups.Playlists)]
    public static Task TestNestedRadioSuggestionsAsync()
    {
        const string json = """
            {"contents":{"singleColumnMusicWatchNextResultsRenderer":{"tabbedRenderer":{"watchNextTabbedResultsRenderer":{
              "tabs":[{"tabRenderer":{"content":{"musicQueueRenderer":{
                "subHeaderChipCloud":{"chipCloudRenderer":{"chips":[
                  {"chipCloudChipRenderer":{"text":{"simpleText":"All"},
                    "navigationEndpoint":{"watchEndpoint":{"playlistId":"RDATGrockE"}}}}
                ]}},
                "content":{"playlistPanelRenderer":{"playlistId":"RDATGrockEpX","contents":[],
                  "subHeaderChipCloud":{"chipCloudRenderer":{"chips":[
                    {"chipCloudChipRenderer":{"text":{"simpleText":"New releases"},
                      "navigationEndpoint":{"watchEndpoint":{"playlistId":"RDATtXGrockEpXdX"}}}},
                    {"chipCloudChipRenderer":{"text":{"simpleText":"Hidden"},
                      "navigationEndpoint":{"watchEndpoint":{"playlistId":"RDATtXGrockEpX"}}}}
                  ]}}
                }}
              }}}}]
            }}}}}
            """;
        var chips = MusicRadioResponse.Parse(json).Chips;
        TestAssert.Equal(1, chips.Count);
        TestAssert.Equal("dX", chips[0].Key);
        var split = MusicRadioResponse.Parse(json.Replace("All", "Live").Replace("RDATGrockE\"", "RDATGrockEkY\""));
        TestAssert.True(split.Chips.Select(c => c.Key).SequenceEqual(["kY", "dX"]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio parser: contextual chips keep the selected genre and expose only unambiguous additions", Group = TestGroups.Playlists)]
    public static Task TestContextualChipsAsync()
    {
        const string json = """
            {"contents":{"singleColumnMusicWatchNextResultsRenderer":{"tabbedRenderer":{"watchNextTabbedResultsRenderer":{
              "tabs":[{"tabRenderer":{"content":{"musicQueueRenderer":{
                "content":{"playlistPanelRenderer":{"playlistId":"RDATGhiphopEvfEDDkyMFhJM","contents":[]}},
                "subHeaderChipCloud":{"chipCloudRenderer":{"chips":[
                  {"chipCloudChipRenderer":{"text":{"simpleText":"\u0412\u0441\u0435"},"isSelected":true,
                    "navigationEndpoint":{"watchEndpoint":{"playlistId":"RDATGhiphopEvfEDDkyMFhJM"}}}},
                  {"chipCloudChipRenderer":{"text":{"simpleText":"Popular"},
                    "navigationEndpoint":{"watchEndpoint":{"playlistId":"RDATpXGhiphopEvfEDDkyMFhJM"}}}},
                  {"chipCloudChipRenderer":{"text":{"runs":[{"text":"New releases"}]},
                    "navigationEndpoint":{"queueUpdateCommand":{"fetchContentsCommand":{"watchEndpoint":{"playlistId":"RDATGhiphopEdXvfEDDkyMFhJM"}}}}}},
                  {"chipCloudChipRenderer":{"text":{"simpleText":"Reset"},
                    "navigationEndpoint":{"watchEndpoint":{"playlistId":"RDATGhiphopE"}}}},
                  {"chipCloudChipRenderer":{"text":{"simpleText":"Ambiguous"},
                    "navigationEndpoint":{"watchEndpoint":{"playlistId":"RDATGhiphopEpXdX"}}}},
                  {"chipCloudChipRenderer":{"text":{"simpleText":"Synthpop"},
                    "navigationEndpoint":{"watchEndpoint":{"playlistId":"RDATGsynthE"}}}}
                ]}}
              }}}}]
            }}}}}
            """;
        var chips = MusicRadioResponse.Parse(json).Chips;
        TestAssert.Equal(4, chips.Count);
        TestAssert.True(chips[0].IsDefaultAll && chips[0].Token == null);
        TestAssert.Equal("pX", chips[1].Key);
        TestAssert.Equal("dX", chips[2].Key);
        TestAssert.Equal("GsynthE", chips[3].Key);
        TestAssert.Equal("Synthpop", chips[3].Token?.FallbackLabel);

        using var doc = System.Text.Json.JsonDocument.Parse(json.Replace(
            "RDATGhiphopEvfEDDkyMFhJM", "RDAMVMfEDDkyMFhJM", StringComparison.Ordinal));
        var requested = new MusicRadioResponse(doc.RootElement, requestedPlaylistId: "RDATGhiphopE").Chips;
        TestAssert.True(chips.Select(c => c.Key).SequenceEqual(requested.Select(c => c.Key)));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio parser: reads chips, wrapper/direct renderers, artist evidence and continuation", Group = TestGroups.Playlists)]
    public static Task TestPrimaryRadioResponseAsync()
    {
        const string json = """
            {
              "contents": {
                "singleColumnMusicWatchNextResultsRenderer": {
                  "tabbedRenderer": {
                    "watchNextTabbedResultsRenderer": {
                      "tabs": [{
                        "tabRenderer": {
                          "content": {
                            "musicQueueRenderer": {
                              "subHeaderChipCloud": {
                                "chipCloudRenderer": {
                                  "chips": [
                                    {
                                      "chipCloudChipRenderer": {
                                        "isSelected": true,
                                        "text": { "runs": [{ "text": "All" }] },
                                        "navigationEndpoint": {
                                          "queueUpdateCommand": {
                                            "fetchContentsCommand": {
                                              "watchEndpoint": { "playlistId": "RDAMVMfEDDkyMFhJM" }
                                            }
                                          }
                                        }
                                      }
                                    },
                                    {
                                      "chipCloudChipRenderer": {
                                        "isSelected": false,
                                        "text": { "runs": [{ "text": "Deep cuts" }] },
                                        "navigationEndpoint": {
                                          "queueUpdateCommand": {
                                            "fetchContentsCommand": {
                                              "watchEndpoint": { "playlistId": "RDATpXvfEDDkyMFhJM" }
                                            }
                                          }
                                        }
                                      }
                                    },
                                    {
                                      "chipCloudChipRenderer": {
                                        "isSelected": false,
                                        "text": { "runs": [{ "text": "Synthpop" }] },
                                        "navigationEndpoint": {
                                          "queueUpdateCommand": {
                                            "fetchContentsCommand": {
                                              "watchEndpoint": { "playlistId": "RDATG01fszEvfEDDkyMFhJM" }
                                            }
                                          }
                                        }
                                      }
                                    }
                                  ]
                                }
                              },
                              "content": {
                                "playlistPanelRenderer": {
                                  "playlistId": "RDAMVMfEDDkyMFhJM",
                                  "isInfinite": true,
                                  "contents": [
                                    {
                                      "playlistPanelVideoRenderer": {
                                        "videoId": "fEDDkyMFhJM",
                                        "title": { "runs": [{ "text": "Seed Song" }] },
                                        "lengthText": { "runs": [{ "text": "3:20" }] },
                                        "longBylineText": {
                                          "runs": [
                                            {
                                              "text": "Artist A",
                                              "navigationEndpoint": {
                                                "browseEndpoint": {
                                                  "browseId": "UCaaaaaaaaaaaaaaaaaaaaaa",
                                                  "browseEndpointContextSupportedConfigs": {
                                                    "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ARTIST" }
                                                  }
                                                }
                                              }
                                            },
                                            { "text": " • " },
                                            { "text": "1M plays" }
                                          ]
                                        },
                                        "thumbnail": { "thumbnails": [{ "url": "https://img/seed.jpg", "width": 120, "height": 120 }] },
                                        "navigationEndpoint": {
                                          "watchEndpoint": {
                                            "watchEndpointMusicSupportedConfigs": {
                                              "watchEndpointMusicConfig": { "musicVideoType": "MUSIC_VIDEO_TYPE_OFFICIAL_SOURCE_MUSIC" }
                                            }
                                          }
                                        }
                                      }
                                    },
                                    { "automixPreviewVideoRenderer": { "content": {} } },
                                    {
                                      "playlistPanelVideoWrapperRenderer": {
                                        "primaryRenderer": {
                                          "playlistPanelVideoRenderer": {
                                            "videoId": "abcDEF12345",
                                            "title": { "runs": [{ "text": "Wrapped Song" }] },
                                            "lengthText": { "runs": [{ "text": "4:05" }] },
                                            "longBylineText": { "runs": [
                                              { "text": "Artist B" }, { "text": " & " },
                                              { "text": "Featured artist", "navigationEndpoint": { "browseEndpoint": {
                                                "browseId": "UCaaaaaaaaaaaaaaaaaaaaaa",
                                                "browseEndpointContextSupportedConfigs": {
                                                  "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ARTIST" }
                                                }
                                              } } }
                                            ] },
                                            "thumbnail": {
                                              "thumbnails": [
                                                { "url": "https://img/sm.jpg", "width": 60, "height": 60 },
                                                { "url": "https://img/lg.jpg", "width": 240, "height": 240 },
                                                { "url": "https://img/bad.jpg", "width": "480", "height": 4294967296 }
                                              ]
                                            },
                                            "navigationEndpoint": {
                                              "watchEndpoint": {
                                                "watchEndpointMusicSupportedConfigs": {
                                                  "watchEndpointMusicConfig": { "musicVideoType": "MUSIC_VIDEO_TYPE_OMV" }
                                                }
                                              }
                                            }
                                          }
                                        }
                                      }
                                    }
                                  ],
                                  "continuations": [
                                    { "nextRadioContinuationData": { "continuation": "TOKEN_NEXT_1" } }
                                  ]
                                }
                              }
                            }
                          }
                        }
                      }]
                    }
                  }
                }
              }
            }
            """;

        var page = MusicRadioResponse.Parse(json, "fEDDkyMFhJM").ToPage();
        TestAssert.True(!page.IsFallbackQueue);
        TestAssert.True(page.IsInfinite);
        TestAssert.Equal("RDAMVMfEDDkyMFhJM", page.ResolvedPlaylistId);
        TestAssert.Equal("TOKEN_NEXT_1", page.ContinuationToken);
        TestAssert.Equal(3, page.Chips.Count);
        TestAssert.True(page.Chips[0].IsDefaultAll && page.Chips[0].IsSelected);
        TestAssert.Equal("pX", page.Chips[1].Token?.Code);
        TestAssert.Equal("G01fszE", page.Chips[2].Token?.Code);
        TestAssert.Equal("Synthpop", page.Chips[2].ServerLabel);
        TestAssert.Equal("Synthpop", page.Chips[2].Token?.FallbackLabel);

        TestAssert.Equal(2, page.Tracks.Count);
        TestAssert.Equal("Artist A", page.Tracks[0].Author);
        TestAssert.Equal("UCaaaaaaaaaaaaaaaaaaaaaa", page.Tracks[0].ChannelId);
        TestAssert.True(page.Tracks[0].IsOfficialArtist && page.Tracks[0].IsMusic);
        TestAssert.Equal(TimeSpan.FromSeconds(200), page.Tracks[0].Duration);
        TestAssert.Equal("Wrapped Song", page.Tracks[1].Title);
        TestAssert.Equal("Artist B", page.Tracks[1].Author);
        TestAssert.Null(page.Tracks[1].ChannelId);
        TestAssert.True(!page.Tracks[1].IsOfficialArtist);
        TestAssert.Equal("https://img/lg.jpg", page.Tracks[1].ThumbnailUrl);
        TestAssert.True(!page.Tracks[1].IsMusic);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio parser: distinguishes valid RDAMPL 'Your Queue' from invalid filter fallback and reads continuation", Group = TestGroups.Playlists)]
    public static Task TestRdamplFallbackAndContinuationAsync()
    {
        const string validRdampl = """
            {
              "contents": {
                "singleColumnMusicWatchNextResultsRenderer": {
                  "tabbedRenderer": {
                    "watchNextTabbedResultsRenderer": {
                      "tabs": [{
                        "tabRenderer": {
                          "content": {
                            "musicQueueRenderer": {
                              "header": { "musicQueueHeaderRenderer": { "subtitle": { "runs": [{ "text": "Your Queue" }] } } },
                              "content": {
                                "playlistPanelRenderer": {
                                  "playlistId": "RDAMPLPLtest",
                                  "isInfinite": true,
                                  "contents": [
                                    { "playlistPanelVideoRenderer": { "videoId": "fEDDkyMFhJM", "title": { "runs": [{ "text": "A" }] } } },
                                    { "playlistPanelVideoRenderer": { "videoId": "fsGjRf-N71I", "title": { "runs": [{ "text": "B" }] } } }
                                  ],
                                  "continuations": [{ "nextRadioContinuationData": { "continuation": "CONT_PL" } }]
                                }
                              }
                            }
                          }
                        }
                      }]
                    }
                  }
                }
              }
            }
            """;
        var plPage = MusicRadioResponse.Parse(validRdampl, "fEDDkyMFhJM").ToPage();
        TestAssert.True(!plPage.IsFallbackQueue);
        TestAssert.Equal("CONT_PL", plPage.ContinuationToken);
        TestAssert.Equal(2, plPage.Tracks.Count);

        const string invalidFilterFallback = """
            {
              "contents": {
                "singleColumnMusicWatchNextResultsRenderer": {
                  "tabbedRenderer": {
                    "watchNextTabbedResultsRenderer": {
                      "tabs": [{
                        "tabRenderer": {
                          "content": {
                            "musicQueueRenderer": {
                              "header": { "musicQueueHeaderRenderer": { "subtitle": { "runs": [{ "text": "Your Queue" }] } } },
                              "content": {
                                "playlistPanelRenderer": {
                                  "contents": [
                                    { "playlistPanelVideoRenderer": { "videoId": "fEDDkyMFhJM", "title": { "runs": [{ "text": "Seed" }] } } },
                                    { "playlistPanelVideoRenderer": { "videoId": "11111111111" } },
                                    { "playlistPanelVideoRenderer": { "videoId": "22222222222", "title": { "simpleText": "  " } } }
                                  ]
                                }
                              }
                            }
                          }
                        }
                      }]
                    }
                  }
                }
              }
            }
            """;
        var fbPage = MusicRadioResponse.Parse(invalidFilterFallback, "yt_fEDDkyMFhJM").ToPage();
        TestAssert.True(fbPage.IsFallbackQueue);

        const string continuationJson = """
            {
              "continuationContents": {
                "playlistPanelContinuation": {
                  "playlistId": "RDATpXvfEDDkyMFhJM",
                  "contents": [
                    { "playlistPanelVideoRenderer": { "videoId": "11111111111", "title": { "simpleText": "Cont 1" } } },
                    { "playlistPanelVideoRenderer": { "videoId": "11111111111", "title": { "simpleText": "Duplicate" } } },
                    { "continuationItemRenderer": { "continuationEndpoint": { "continuationCommand": { "token": "CONT_2" } } } }
                  ]
                }
              }
            }
            """;
        var contPage = MusicRadioResponse.Parse(continuationJson).ToPage();
        TestAssert.True(!contPage.IsFallbackQueue);
        TestAssert.Equal("CONT_2", contPage.ContinuationToken);
        TestAssert.Equal(1, contPage.Tracks.Count);
        return Task.CompletedTask;
    }
}