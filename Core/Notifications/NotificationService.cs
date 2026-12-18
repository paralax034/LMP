using System.Collections.ObjectModel;
using Avalonia.Threading;
using LMP.Core.Data.Repositories;

namespace LMP.Core.Notifications;

/// <summary>
/// Notification service: history, toast queue, auto-cleanup.
/// <para>
/// Unread count is O(1) via <see cref="_unreadCount"/>,
/// auto-cleanup runs via <see cref="PeriodicTimer"/> in a background thread.
/// </para>
/// </summary>
public sealed partial class NotificationService : ObservableObject, IDisposable
{
    private readonly LibraryService _libraryService;
    private readonly INotificationRepository _repository;

    private const int DefaultToastDuration = 4000;

    // O(1) counter, updated on every collection mutation
    private int _unreadCount;
    private int _activeTaskCount;
    private readonly HashSet<string> _activeTaskKeys = new(StringComparer.Ordinal);
    private readonly Lock _taskStateLock = new();

    public ObservableCollection<Notification> Notifications { get; } = [];

    /// <inheritdoc cref="_unreadCount"/>
    public int UnreadCount => _unreadCount;
    public bool HasUnread => _unreadCount > 0;

    /// <summary>
    /// Number of active cloud background tasks in the notification panel (thread-safe).
    /// </summary>
    public int ActiveTaskCount => Volatile.Read(ref _activeTaskCount);
    public bool HasActiveTasks => Volatile.Read(ref _activeTaskCount) > 0;

    /// <summary>
    /// Event raised when the state of any background task changes.
    /// </summary>
    public event Action? OnTasksChanged;

    private Notification? _currentToast;
    public Notification? CurrentToast
    {
        get => _currentToast;
        private set => SetProperty(ref _currentToast, value);
    }

    public bool IsToastVisible => CurrentToast != null;

    private readonly Lock _toastLock = new();
    private CancellationTokenSource? _toastCts;
    private CancellationTokenSource? _cleanupCts;
    private bool _isInitialized;

    /// <summary>
    /// Maximum notifications in memory. Limited to 100 to preserve maximum UI responsiveness.
    /// </summary>
    private int MaxNotifications => Math.Clamp(_libraryService.Settings.Notifications.MaxInPanelCount, 10, 100);

    public NotificationService(LibraryService libraryService, INotificationRepository repository)
    {
        _libraryService = libraryService;
        _repository = repository;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        Log.Info("[NotificationService] Initialized");
    }

    #region Initialization

    /// <summary>
    /// Loads history from the DB and starts background auto-cleanup.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_isInitialized) return;

        try
        {
            var loadedNotifications = await _repository.GetRecentAsync(MaxNotifications, ct);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                for (int i = 0; i < loadedNotifications.Count; i++)
                {
                    var n = loadedNotifications[i];
                    Notifications.Add(n);
                    if (!n.IsRead) _unreadCount++;
                }

                RaiseUnreadProperties();
            });

            _isInitialized = true;
            Log.Info($"[NotificationService] Loaded {loadedNotifications.Count} notifications from DB");

            StartAutoCleanup();
        }
        catch (Exception ex)
        {
            Log.Error($"[NotificationService] Failed to load history: {ex.Message}");
            _isInitialized = true;
        }
    }

    #endregion

    #region Public API

    /// <summary>
    /// Displays a toast notification and adds it to the history.
    /// </summary>
    public async Task ShowToastAsync(
        string titleKey,
        string messageKey,
        NotificationSeverity severity = NotificationSeverity.Info,
        int durationMs = 0,
        object[]? messageArgs = null,
        CancellationToken ct = default,
        string? trackId = null,
        string? trackTitle = null,
        string? exceptionDetails = null,
        string? recommendationKey = null)
    {
        if (durationMs <= 0) durationMs = DefaultToastDuration;

        var notification = new Notification
        {
            TitleKey = titleKey,
            MessageKey = messageKey,
            MessageArgs = messageArgs,
            Severity = severity,
            TrackId = trackId,
            TrackTitle = trackTitle,
            ExceptionDetails = exceptionDetails,
            RecommendationKey = recommendationKey
        };

        await PublishAsync(notification, showToast: true, durationMs, ct);
    }

    internal async Task AddToPanelAsync(
      string titleKey,
      string messageKey,
      NotificationSeverity severity = NotificationSeverity.Info,
      object[]? messageArgs = null,
      CancellationToken ct = default,
      string? trackId = null,
      string? trackTitle = null,
      string? exceptionDetails = null,
      string? recommendationKey = null)
    {
        var notification = new Notification
        {
            TitleKey = titleKey,
            MessageKey = messageKey,
            MessageArgs = messageArgs,
            Severity = severity,
            TrackId = trackId,
            TrackTitle = trackTitle,
            ExceptionDetails = exceptionDetails,
            RecommendationKey = recommendationKey
        };

        await PublishAsync(notification, showToast: false, 0, ct);
    }

    /// <summary>
    /// Displays a detailed playback error toast with attempt information.
    /// </summary>
    public async Task ShowPlaybackErrorAsync(
        string titleKey,
        string messageKey,
        string? trackId,
        string? trackTitle,
        IEnumerable<AttemptRecord>? attempts,
        string? exceptionDetails,
        NotificationSeverity severity = NotificationSeverity.Error,
        int durationMs = 0,
        string? recommendationKey = null,
        object[]? messageArgs = null,
        CancellationToken ct = default)
    {
        if (durationMs <= 0) durationMs = DefaultToastDuration;

        var notification = new Notification
        {
            TitleKey = titleKey,
            MessageKey = messageKey,
            MessageArgs = messageArgs,
            Severity = severity,
            TrackId = trackId,
            TrackTitle = trackTitle,
            Attempts = attempts != null ? new ObservableCollection<AttemptRecord>(attempts) : null,
            ExceptionDetails = exceptionDetails,
            RecommendationKey = recommendationKey
        };

        await PublishAsync(notification, showToast: true, durationMs, ct);
    }

    public static async Task ShowOsNotificationAsync(
        string title,
        string message,
        NotificationSeverity severity = NotificationSeverity.Info)
    {
        await OsNotificationHelper.ShowAsync(title, message, severity);
    }

    public void TryPlayErrorSound()
    {
        if (_libraryService.Settings.Audio.PlayErrorSound)
            OsSoundPlayer.PlayError();
    }

    public static void PlaySuccessSound() => OsSoundPlayer.PlaySuccess();

    /// <summary>
    /// Creates or reactively in-place updates an active background task card in the notification panel.
    /// </summary>
    public void UpsertTaskNotification(
        string taskKey,
        string? titleKey,
        string? titleRaw,
        string? messageKey,
        object[]? messageArgs,
        string? messageRaw,
        Func<string>? dynamicMessageFactory,
        string? statusText,
        double progress,
        bool isIndeterminate,
        string? actionKey = null,
        System.Windows.Input.ICommand? actionCommand = null,
        bool isCancelAction = false,
        DateTime? deadlineUtc = null,
        bool hideProgress = false)
    {
        if (string.IsNullOrEmpty(taskKey)) return;

        bool countChanged = false;
        lock (_taskStateLock)
        {
            if (_activeTaskKeys.Add(taskKey))
            {
                Volatile.Write(ref _activeTaskCount, _activeTaskKeys.Count);
                countChanged = true;
            }
        }

        // Always enqueue on UI Dispatcher FIFO to preserve causal order against CompleteTaskNotification.
        Dispatcher.UIThread.Post(() =>
        {
            Notification? existing = null;
            for (int i = 0; i < Notifications.Count; i++)
            {
                if (Notifications[i].IsTask &&
                    Notifications[i].IsTaskActive &&
                    string.Equals(Notifications[i].TaskKey, taskKey, StringComparison.Ordinal))
                {
                    existing = Notifications[i];
                    break;
                }
            }

            if (existing != null)
            {
                existing.TitleKey = titleKey;
                existing.TitleRaw = titleRaw;
                existing.MessageKey = messageKey;
                existing.MessageArgs = messageArgs;
                existing.MessageRaw = messageRaw;
                existing.DynamicMessageFactory = dynamicMessageFactory;
                existing.TaskStatusText = statusText;
                existing.TaskProgress = Math.Clamp(progress, 0.0, 1.0);
                existing.IsTaskIndeterminate = isIndeterminate;
                existing.IsTaskProgressHidden = hideProgress;
                existing.TaskDeadlineUtc = deadlineUtc;
                existing.TaskActionKey = actionKey;
                existing.TaskActionCommand = actionCommand;
                existing.IsCancelAction = isCancelAction;
                existing.NotifyVisualStateChanged();
            }
            else
            {
                var taskNotif = new Notification
                {
                    TaskKey = taskKey,
                    IsTask = true,
                    IsTaskActive = true,
                    IsRead = true,
                    TitleKey = titleKey,
                    TitleRaw = titleRaw,
                    MessageKey = messageKey,
                    MessageArgs = messageArgs,
                    MessageRaw = messageRaw,
                    DynamicMessageFactory = dynamicMessageFactory,
                    TaskStatusText = statusText,
                    TaskProgress = Math.Clamp(progress, 0.0, 1.0),
                    IsTaskIndeterminate = isIndeterminate,
                    IsTaskProgressHidden = hideProgress,
                    TaskDeadlineUtc = deadlineUtc,
                    TaskActionKey = actionKey,
                    TaskActionCommand = actionCommand,
                    IsCancelAction = isCancelAction,
                    Severity = NotificationSeverity.Info
                };

                Notifications.Insert(0, taskNotif);
            }

            if (countChanged)
            {
                OnPropertyChanged(nameof(ActiveTaskCount));
                OnPropertyChanged(nameof(HasActiveTasks));
            }

            OnTasksChanged?.Invoke();
        });
    }

    /// <summary>
    /// Completes an active background task in place (converting it into a history entry with a checkmark)
    /// or removes it without a trace if the operation was mutually annihilated (<paramref name="removeIfAnnihilated"/>).
    /// </summary>
    public void CompleteTaskNotification(
        string taskKey,
        string? completedMessageKey = null,
        object[]? completedMessageArgs = null,
        string? completedMessageRaw = null,
        Func<string>? dynamicMessageFactory = null,
        NotificationSeverity severity = NotificationSeverity.Success,
        bool removeIfAnnihilated = false)
    {
        if (string.IsNullOrEmpty(taskKey)) return;

        bool wasActive;
        lock (_taskStateLock)
        {
            wasActive = _activeTaskKeys.Remove(taskKey);
            if (wasActive)
                Volatile.Write(ref _activeTaskCount, _activeTaskKeys.Count);
        }

        Dispatcher.UIThread.Post(() =>
        {
            Notification? existing = null;
            int idx = -1;
            for (int i = 0; i < Notifications.Count; i++)
            {
                if (Notifications[i].IsTask &&
                    Notifications[i].IsTaskActive &&
                    string.Equals(Notifications[i].TaskKey, taskKey, StringComparison.Ordinal))
                {
                    existing = Notifications[i];
                    idx = i;
                    break;
                }
            }

            if (existing != null)
            {
                if (removeIfAnnihilated)
                {
                    Notifications.RemoveAt(idx);
                }
                else
                {
                    existing.IsTaskActive = false;
                    existing.TaskProgress = 1.0;
                    existing.IsTaskIndeterminate = false;
                    existing.TaskStatusText = null;
                    existing.TaskActionKey = null;
                    existing.TaskActionRaw = null;
                    existing.TaskActionCommand = null;
                    existing.IsCancelAction = false;
                    existing.Severity = severity;
                    existing.Timestamp = DateTime.UtcNow;

                    string? fallbackDynamicSnapshot =
                        string.IsNullOrEmpty(completedMessageKey)
                        && string.IsNullOrEmpty(completedMessageRaw)
                        && dynamicMessageFactory == null
                        && existing.DynamicMessageFactory != null
                            ? existing.Message
                            : null;

                    existing.DynamicMessageFactory = dynamicMessageFactory;
                    if (!string.IsNullOrEmpty(completedMessageKey))
                    {
                        existing.MessageKey = completedMessageKey;
                        existing.MessageArgs = completedMessageArgs;
                        existing.MessageRaw = null;
                    }
                    else if (!string.IsNullOrEmpty(completedMessageRaw))
                    {
                        existing.MessageKey = null;
                        existing.MessageArgs = null;
                        existing.MessageRaw = completedMessageRaw;
                    }
                    else if (existing.DynamicMessageFactory != null)
                    {
                        existing.MessageKey = null;
                        existing.MessageArgs = null;
                        existing.MessageRaw = existing.Message;
                    }
                    else if (fallbackDynamicSnapshot != null)
                    {
                        existing.MessageKey = null;
                        existing.MessageArgs = null;
                        existing.MessageRaw = fallbackDynamicSnapshot;
                    }

                    existing.NotifyVisualStateChanged();
                    _ = PersistAsync(existing);
                }
            }

            if (wasActive)
            {
                OnPropertyChanged(nameof(ActiveTaskCount));
                OnPropertyChanged(nameof(HasActiveTasks));
            }

            OnTasksChanged?.Invoke();
        });
    }

    private void OnLanguageChanged(object? sender, string langCode)
    {
        void RefreshAllOnUi()
        {
            for (int i = 0; i < Notifications.Count; i++)
                Notifications[i].NotifyVisualStateChanged();
        }

        if (Dispatcher.UIThread.CheckAccess())
            RefreshAllOnUi();
        else
            Dispatcher.UIThread.Post(RefreshAllOnUi);
    }

    private void RecalculateActiveTasks()
    {
        lock (_taskStateLock)
        {
            _activeTaskKeys.Clear();
            for (int i = 0; i < Notifications.Count; i++)
            {
                var n = Notifications[i];
                if (n.IsTask && n.IsTaskActive && !string.IsNullOrEmpty(n.TaskKey))
                    _activeTaskKeys.Add(n.TaskKey);
            }
            Volatile.Write(ref _activeTaskCount, _activeTaskKeys.Count);
        }

        OnPropertyChanged(nameof(ActiveTaskCount));
        OnPropertyChanged(nameof(HasActiveTasks));
    }

    private async Task PublishAsync(Notification notification, bool showToast, int durationMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        await AddToHistoryAsync(notification);
        await PersistAsync(notification);

        if (!showToast)
            return;

        ct.ThrowIfCancellationRequested();
        await ShowToastInternalAsync(notification, durationMs, ct);
    }

    #endregion

    #region Auto-Cleanup

    /// <summary>
    /// Starts the background notification auto-cleanup timer.
    /// Runs on the <see cref="ThreadPool"/> without blocking the UI.
    /// </summary>
    private void StartAutoCleanup()
    {
        var settings = _libraryService.Settings.Notifications;
        if (!settings.AutoCleanupEnabled) return;

        _cleanupCts = new CancellationTokenSource();
        var token = _cleanupCts.Token;

        _ = Task.Run(() => RunCleanupLoopAsync(settings, token), token);
    }

    private async Task RunCleanupLoopAsync(NotificationSettings settings, CancellationToken ct)
    {
        var interval = TimeSpan.FromMinutes(settings.CleanupCheckIntervalMinutes);
        using var timer = new PeriodicTimer(interval);

        try
        {
            // First run — immediately on startup
            await CleanupOldNotificationsAsync(settings, ct);

            while (await timer.WaitForNextTickAsync(ct))
                await CleanupOldNotificationsAsync(settings, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn($"[NotificationService] Cleanup loop error: {ex.Message}");
        }
    }

    /// <summary>
    /// Removes notifications older than <see cref="NotificationSettings.AutoCleanupAfterHours"/> hours.
    /// UI operations are executed via <see cref="Dispatcher.UIThread"/>.
    /// </summary>
    private async Task CleanupOldNotificationsAsync(NotificationSettings settings, CancellationToken ct)
    {
        var threshold = DateTime.UtcNow - TimeSpan.FromHours(settings.AutoCleanupAfterHours);

        // Collect candidates off the UI thread
        List<Notification>? toRemove = null;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            toRemove = [.. Notifications.Where(n => !n.IsTaskActive && n.Timestamp < threshold)];
        });

        if (toRemove is not { Count: > 0 }) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var n in toRemove)
            {
                if (Notifications.Remove(n) && !n.IsRead)
                    _unreadCount = Math.Max(0, _unreadCount - 1);
            }

            RaiseUnreadProperties();
        });

        try
        {
            await _repository.DeleteOlderThanAsync(threshold, ct);
        }
        catch (Exception ex)
        {
            Log.Warn($"[NotificationService] Cleanup DB error: {ex.Message}");
        }

        Log.Info($"[NotificationService] Auto-cleanup removed {toRemove.Count} old notifications");
    }

    #endregion

    #region Persistence

    private async Task PersistAsync(Notification notification)
    {
        try
        {
            await _repository.AddAsync(notification);
            await _repository.PruneAsync(MaxNotifications * 2);
        }
        catch (Exception ex)
        {
            Log.Warn($"[NotificationService] Failed to persist: {ex.Message}");
        }
    }



    #endregion

    #region Internal Methods

    private async Task AddToHistoryAsync(Notification notification)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Notifications.Insert(0, notification);

            // Maintain O(1) counter
            if (!notification.IsRead) _unreadCount++;

            // Evict the oldest items while maintaining the counter
            int historyCount = 0;
            for (int i = 0; i < Notifications.Count; i++)
            {
                if (!Notifications[i].IsTaskActive)
                    historyCount++;
            }

            while (historyCount > MaxNotifications)
            {
                int evictIndex = -1;
                for (int i = Notifications.Count - 1; i >= 0; i--)
                {
                    if (!Notifications[i].IsTaskActive)
                    {
                        evictIndex = i;
                        break;
                    }
                }

                if (evictIndex < 0)
                    break;

                var victim = Notifications[evictIndex];
                if (!victim.IsRead) _unreadCount = Math.Max(0, _unreadCount - 1);
                Notifications.RemoveAt(evictIndex);
                historyCount--;
            }

            RaiseUnreadProperties();
        });
    }

    private async Task ShowToastInternalAsync(Notification notification, int durationMs, CancellationToken ct)
    {
        CancellationToken localToken;
        lock (_toastLock)
        {
            _toastCts?.Cancel();
            _toastCts?.Dispose();
            _toastCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            localToken = _toastCts.Token;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            CurrentToast = notification;
            OnPropertyChanged(nameof(IsToastVisible));
        });

        _ = AutoDismissToastAsync(notification, durationMs, localToken);
    }

    private async Task AutoDismissToastAsync(Notification notification, int durationMs, CancellationToken ct)
    {
        try
        {
            await Task.Delay(durationMs, ct);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (CurrentToast == notification)
                {
                    CurrentToast = null;
                    OnPropertyChanged(nameof(IsToastVisible));
                }
            });
        }
        catch (OperationCanceledException) { }
    }

    #endregion

    #region UI Commands

    /// <summary>
    /// Marks all notifications as read and saves changes to the DB.
    /// </summary>
    public void MarkAllAsRead()
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var notification in Notifications)
                notification.IsRead = true;

            _unreadCount = 0;
            RaiseUnreadProperties();
        });

        _ = Task.Run(async () =>
        {
            try { await _repository.MarkAllAsReadAsync(); }
            catch (Exception ex) { Log.Warn($"[NotificationService] MarkAllAsRead DB error: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Removes all notifications from memory and the DB.
    /// </summary>
    public void ClearAll()
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Preserve active pending tasks, clearing only completed notification history
            for (int i = Notifications.Count - 1; i >= 0; i--)
            {
                if (!Notifications[i].IsTaskActive)
                    Notifications.RemoveAt(i);
            }

            _unreadCount = 0;
            RecalculateActiveTasks();
            RaiseUnreadProperties();
            OnTasksChanged?.Invoke();
        });

        _ = Task.Run(async () =>
        {
            try { await _repository.ClearAllAsync(); }
            catch (Exception ex) { Log.Warn($"[NotificationService] ClearAll DB error: {ex.Message}"); }
        });
    }

    public void Remove(Notification notification)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Notifications.Remove(notification))
            {
                if (!notification.IsRead) _unreadCount = Math.Max(0, _unreadCount - 1);
                if (notification.IsTaskActive)
                {
                    RecalculateActiveTasks();
                    OnTasksChanged?.Invoke();
                }
                RaiseUnreadProperties();
            }
        });

        _ = Task.Run(async () =>
        {
            try { await _repository.DeleteByIdAsync(notification.Id).ConfigureAwait(false); }
            catch (Exception ex) { Log.Warn($"[NotificationService] Remove DB error: {ex.Message}"); }
        });
    }

    public void DismissToast()
    {
        lock (_toastLock)
        {
            try { _toastCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        Dispatcher.UIThread.Post(() =>
        {
            CurrentToast = null;
            OnPropertyChanged(nameof(IsToastVisible));
        });
    }

    /// <summary>
    /// Raises PropertyChanged for the unread counter.
    /// Called only after mutations — not in the hot binding path.
    /// </summary>
    private void RaiseUnreadProperties()
    {
        OnPropertyChanged(nameof(UnreadCount));
        OnPropertyChanged(nameof(HasUnread));
    }

#if DEBUG
    /// <summary>
    /// Generates a set of test notifications to benchmark UI panel performance.
    /// </summary>
    /// <param name="count">Number of notifications to create.</param>
    /// <param name="clearExisting">Flag to clear existing history first.</param>
    public async Task SeedDebugNotificationsAsync(int count = 100, bool clearExisting = true)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            PopulateDebugNotifications(count, clearExisting);
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() => PopulateDebugNotifications(count, clearExisting));
    }

    private void PopulateDebugNotifications(int count, bool clearExisting)
    {
        if (clearExisting)
        {
            Notifications.Clear();
            _unreadCount = 0;
        }

        bool isRu = LocalizationService.Instance.CurrentLanguageCode == "ru";

        var severities = new[]
        {
            NotificationSeverity.Info,
            NotificationSeverity.Success,
            NotificationSeverity.Warning,
            NotificationSeverity.Error
        };

        for (int i = 0; i < count; i++)
        {
            var severity = severities[i % severities.Length];
            bool isError = severity == NotificationSeverity.Error;
            bool isWarning = severity == NotificationSeverity.Warning;

            string severityName = severity switch
            {
                NotificationSeverity.Info => isRu ? "Инфо" : "Info",
                NotificationSeverity.Success => isRu ? "Успешно" : "Success",
                NotificationSeverity.Warning => isRu ? "Предупреждение" : "Warning",
                NotificationSeverity.Error => isRu ? "Ошибка" : "Error",
                _ => isRu ? "Заметка" : "Notice"
            };

            string title = isRu
                ? $"Тестовое уведомление #{i + 1} ({severityName})"
                : $"Test Notification #{i + 1} ({severityName})";

            string message = severity switch
            {
                NotificationSeverity.Error => isRu
                    ? $"Сбой потока воспроизведения при расшифровке подписи для потока #{i + 1}."
                    : $"Sample playback stream failure occurred while resolving cipher for stream #{i + 1}.",
                NotificationSeverity.Warning => isRu
                    ? $"Обнаружена повышенная задержка при загрузке аудио-сегмента #{i + 1}."
                    : $"High latency detected while downloading audio segment #{i + 1}.",
                NotificationSeverity.Success => isRu
                    ? $"Синхронизация треков успешно завершена для пакета #{i + 1}."
                    : $"Track synchronization completed successfully for batch #{i + 1}.",
                _ => isRu
                    ? $"Диагностическое событие телеметрии получено для пакета #{i + 1}."
                    : $"Diagnostic test event dispatched for telemetry chunk #{i + 1}."
            };

            string? recommendation = isWarning
                ? (isRu ? "Проверьте настройки прокси или сетевое подключение." : "Check your proxy or network connection.")
                : null;

            var notification = new Notification
            {
                TitleRaw = title,
                MessageRaw = message,
                Severity = severity,
                IsRead = i >= 5,
                Timestamp = DateTime.UtcNow.AddMinutes(-i * 3),
                TrackId = (isError || isWarning) ? "dQw4w9WgXcQ" : null,
                TrackTitle = (isError || isWarning) ? $"Rick Astley - Never Gonna Give You Up (Track #{i + 1})" : null,
                RecommendationRaw = recommendation,
                ExceptionDetails = isError
                    ? $"LMP.Core.Exceptions.StreamUnavailableException: Stream not found for itag 251\n" +
                      $"   at LMP.Core.Youtube.Streams.StreamClient.GetAsync(VideoId id) in StreamClient.cs:line 142\n" +
                      $"   at LMP.Core.Audio.PlaybackEngine.ResolveAsync(TrackInfo track) in PlaybackEngine.cs:line 320"
                    : null,
                Attempts = isError
                    ? new ObservableCollection<AttemptRecord>
                    {
                        new("ANDROID", false, "HTTP 403 Forbidden", DateTime.UtcNow.AddSeconds(-30)),
                        new("WEB_REMIX", false, isRu ? "Сбой расшифровки N-Token" : "N-Token decryption failed", DateTime.UtcNow.AddSeconds(-20)),
                        new("TVHTML5", true, null, DateTime.UtcNow.AddSeconds(-10))
                    }
                    : null
            };

            Notifications.Add(notification);
            if (!notification.IsRead)
                _unreadCount++;
        }

        RaiseUnreadProperties();
        Log.Info($"[NotificationService] Seeded {count} debug notifications (Unread: {_unreadCount})");
    }
#endif

    #endregion

    #region Dispose

    public void Dispose()
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        _cleanupCts?.Cancel();
        _cleanupCts?.Dispose();
        lock (_toastLock)
        {
            _toastCts?.Cancel();
            _toastCts?.Dispose();
            _toastCts = null;
        }
        Notifications.Clear();
        CurrentToast = null;
        Log.Info("[NotificationService] Disposed");
    }

    #endregion
}