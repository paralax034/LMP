// System namespaces
global using System;
global using System.Collections.Generic;
global using System.Threading;
global using System.Threading.Tasks;
// MVVM generators (CommunityToolkit.Mvvm)
global using CommunityToolkit.Mvvm.ComponentModel;
global using CommunityToolkit.Mvvm.Input;
global using LMP.Core.Audio;
global using LMP.Core.Audio.Dsp;
global using LMP.Core.Helpers;
global using LMP.Core.Helpers.Extensions;
global using LMP.Core.Imaging;
global using LMP.Core.Integrations.Discord;
global using LMP.Core.Integrations.MediaTransport;
global using LMP.Core.Integrations.Updates;
global using LMP.Core.Library;
global using LMP.Core.Library.Sync;
global using LMP.Core.Localization;
// Core namespaces (LMP.Core)
global using LMP.Core.Models;
global using LMP.Core.Networking;
global using LMP.Core.Notifications;
global using LMP.Core.Platform;
global using LMP.Core.Playback;
global using LMP.Core.ViewModels;
global using LMP.Core.Youtube;
global using LMP.Core.Youtube.Account;
global using LMP.UI.Helpers;
// UI namespaces (LMP)
global using LMP.UI.Models;
global using LMP.UI.Services;
global using LMP.UI.ViewModels;
global using Log = LMP.Core.Logger.Log;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("LMP.Core")]
[assembly: InternalsVisibleTo("LMP.Tests")]