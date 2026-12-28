using Android.App;
using Android.Content;
using Android.Util;
using AndroidApp = Android.App.Application;

namespace FamilyLists.Device.Reminders;

/// <summary>A reminder to schedule (planned by Core.Lists).</summary>
public sealed record ScheduledReminder(string Key, DateTimeOffset FireAtUtc, string Title, string Body, string? ListId);

/// <summary>
/// Turns the reminder plan into Android alarms. Each reminder's key maps to its own alarm, so scheduling the whole
/// plan again replaces changed ones and cancels ones no longer planned. The notification text travels only inside
/// the alarm's intent (held by the system), never in a file; only the keys are remembered, to cancel them later.
/// </summary>
public static class ListReminders
{
    public const string ExtraListId = "familylists.listId";
    internal const string ChannelId = "due-reminders";
    private const string NewsChannelId = "group-news";
    internal const string ExtraKey = "key";
    internal const string ExtraTitle = "title";
    internal const string ExtraBody = "body";
    private const string Preferences = "familylists.reminders";
    private const string KeysPreference = "keys";

    private static Func<Task>? _replan;
    private static int _smallIcon;
    private static string _lockScreenText = "Reminder";

    private static Context AppContext => AndroidApp.Context;

    /// <summary>
    /// Call at app start-up. <paramref name="replan"/> recomputes and reschedules everything; it runs after a restart,
    /// an app update and a clock or time-zone change (Android clears alarms then).
    /// </summary>
    public static void Initialize(string channelName, string channelDescription, int smallIcon, string lockScreenText, Func<Task> replan)
    {
        _replan = replan;
        _smallIcon = smallIcon;
        _lockScreenText = lockScreenText;
        var channel = new NotificationChannel(ChannelId, channelName, NotificationImportance.High)
        {
            Description = channelDescription,
            LockscreenVisibility = NotificationVisibility.Private,
        };
        Manager.CreateNotificationChannel(channel);
    }

    /// <summary>A second channel, so news can be silenced in Android's settings without losing the reminders.</summary>
    public static void AddNewsChannel(string name, string description) =>
        Manager.CreateNotificationChannel(new NotificationChannel(NewsChannelId, name, NotificationImportance.Default)
        {
            Description = description,
            LockscreenVisibility = NotificationVisibility.Private,
        });

    /// <summary>Shows news now ("Asha added to Groceries"); tapping opens the list, or the app if there is none.</summary>
    public static void ShowNews(string key, string title, string body, string? listId, string lockScreenText) =>
        Show(key, title, body, listId, NewsChannelId, lockScreenText);

    public static bool NotificationsAllowed => Manager.AreNotificationsEnabled();

    /// <summary>Makes the scheduled alarms exactly match <paramref name="reminders"/>.</summary>
    public static void ScheduleAll(IReadOnlyList<ScheduledReminder> reminders)
    {
        var alarms = (AlarmManager)AppContext.GetSystemService(Context.AlarmService)!;
        var prefs = AppContext.GetSharedPreferences(Preferences, FileCreationMode.Private)!;
        var previous = prefs.GetStringSet(KeysPreference, null)?.ToHashSet() ?? [];
        var current = reminders.Select(r => r.Key).ToHashSet();

        foreach (var gone in previous.Except(current))
        {
            alarms.Cancel(Pending(gone, null));
        }

        foreach (var reminder in reminders)
        {
            var trigger = reminder.FireAtUtc.ToUnixTimeMilliseconds();
            var intent = Pending(reminder.Key, reminder);
            alarms.SetAndAllowWhileIdle(AlarmType.RtcWakeup, trigger, intent);
        }

        prefs.Edit()!.PutStringSet(KeysPreference, current)!.Apply();
        Log.Info("FamilyLists", $"Reminders scheduled: {reminders.Count}");
    }

    internal static void Show(string key, string title, string body, string? listId, string channel = ChannelId, string? lockScreenText = null)
    {
        var context = AppContext;
        var launch = context.PackageManager!.GetLaunchIntentForPackage(context.PackageName!)!;
        launch.SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        if (listId is not null)
        {
            launch.PutExtra(ExtraListId, listId);
        }

        var id = IdFor(key);
        var open = PendingIntent.GetActivity(context, id, launch, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        // On the lock screen only "Reminder" (or similar) is shown; the details appear after unlocking.
        var publicVersion = new Notification.Builder(context, channel)
            .SetSmallIcon(_smallIcon)
            .SetContentTitle(lockScreenText ?? _lockScreenText)
            .Build();

        var notification = new Notification.Builder(context, channel)
            .SetSmallIcon(_smallIcon)
            .SetContentTitle(title)
            .SetContentText(body)
            .SetStyle(new Notification.BigTextStyle().BigText(body))
            .SetContentIntent(open)
            .SetAutoCancel(true)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .SetCategory(channel == ChannelId ? Notification.CategoryReminder : Notification.CategorySocial)
            .Build();
        Manager.Notify(id, notification);
    }

    internal static async Task ReplanAsync()
    {
        try
        {
            if (_replan is not null)
            {
                await _replan();
            }
        }
        catch (Exception ex)
        {
            Log.Error("FamilyLists", $"Re-planning reminders failed: {ex}");
        }
    }

    private static PendingIntent Pending(string key, ScheduledReminder? reminder)
    {
        var intent = new Intent(AppContext, typeof(ReminderAlarmReceiver)).SetAction("familylists.reminder." + key);
        if (reminder is not null)
        {
            intent.PutExtra(ExtraKey, reminder.Key).PutExtra(ExtraTitle, reminder.Title).PutExtra(ExtraBody, reminder.Body);
            if (reminder.ListId is not null)
            {
                intent.PutExtra(ExtraListId, reminder.ListId);
            }
        }

        return PendingIntent.GetBroadcast(AppContext, IdFor(key), intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    private static NotificationManager Manager => (NotificationManager)AppContext.GetSystemService(Context.NotificationService)!;

    /// <summary>Stable notification/alarm id from the key (ids 500000–599999, apart from other notifications).</summary>
    internal static int IdFor(string key)
    {
        var hash = 17;
        foreach (var c in key)
        {
            hash = unchecked((hash * 31) + c);
        }

        return 500000 + (int)((uint)hash % 100000);
    }
}

[BroadcastReceiver(Name = "familylists.reminders.ReminderAlarmReceiver", Exported = false)]
public sealed class ReminderAlarmReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        var key = intent?.GetStringExtra(ListReminders.ExtraKey);
        var title = intent?.GetStringExtra(ListReminders.ExtraTitle);
        if (key is null || title is null)
        {
            return;
        }

        ListReminders.Show(key, title, intent!.GetStringExtra(ListReminders.ExtraBody) ?? "", intent.GetStringExtra(ListReminders.ExtraListId));
    }
}

/// <summary>Restores reminders after a restart, an app update or a clock / time-zone change.</summary>
[BroadcastReceiver(Name = "familylists.reminders.RescheduleReceiver", Exported = true)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced, Intent.ActionTimeChanged, Intent.ActionTimezoneChanged])]
public sealed class RescheduleReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        // Exported only so the system can deliver these protected broadcasts; other apps cannot send them.
        if (intent?.Action is not (Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced or Intent.ActionTimeChanged or Intent.ActionTimezoneChanged))
        {
            return;
        }

        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                await ListReminders.ReplanAsync();
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
