using Android.App;
using Android.Content;
using Android.OS;
using FamilyLists.App.Services;
using FamilyLists.Core.Handover;
using FamilyLists.Storage.Sqlite;
using AppCompatActivity = AndroidX.AppCompat.App.AppCompatActivity;

namespace FamilyLists.App;

/// <summary>
/// The hand-over screen the new app opens (with "start for result", so Android tells us who is asking). It answers
/// only the genuine new app (package and signing certificate checked), asks the person to confirm, and returns
/// everything sealed to the one-time key the new app sent: only that app, at that moment, can open it. Family Lists then
/// stops syncing on this phone for good.
/// </summary>
[Activity(Exported = true, Theme = "@style/Maui.MainTheme.NoActionBar", NoHistory = true, ExcludeFromRecents = true)]
[IntentFilter([HandoverAction], Categories = [Intent.CategoryDefault])]
public sealed class HandoverActivity : AppCompatActivity
{
    public const string HandoverAction = "io.github.saisanthosh97.action.HANDOVER";

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var caller = CallingPackage;
        if (caller is not (NewApp.Package or NewApp.PreviewPackage) || !NewApp.IsGenuine(caller)
            || Intent?.GetStringExtra("key") is not { } keyText || Intent.GetIntExtra("version", 0) != 1)
        {
            Cancel();
            return;
        }

        byte[] receiverKey;
        try
        {
            receiverKey = Convert.FromBase64String(keyText);
        }
        catch (FormatException)
        {
            Cancel();
            return;
        }

        _ = RunAsync(receiverKey);
    }

    private async Task RunAsync(byte[] receiverKey)
    {
        try
        {
            var services = IPlatformApplication.Current!.Services;
            var host = services.GetRequiredService<VaultHost>();
            if (!await host.EnsureOpenAsync())
            {
                await AlertAsync("Nothing to move", "Family Lists isn't set up on this phone.");
                Cancel();
                return;
            }

            if (!await ConfirmAsync(
                    "Move Family Lists?",
                    "Your lists, bills, expenses and groups come over to the new app. Nobody has to join again. "
                    + "Family Lists then stops syncing on this phone, and you can uninstall it."))
            {
                Cancel();
                return;
            }

            var s = host.Services;
            var export = new HandoverExport(
                s.Session, s.Families, s.Settings, new SqliteSyncStore(s.Vault.Database), s.ListRepository, s.BillRepository, s.Bills);
            var sealedBundle = await export.ExportSealedAsync(receiverKey, services.GetRequiredService<AppSettings>().CurrentGroupId);

            var folder = new Java.IO.File(CacheDir, "handover");
            folder.Mkdirs();
            var file = new Java.IO.File(folder, $"bundle-{Guid.NewGuid():N}.bin");
            await File.WriteAllBytesAsync(file.AbsolutePath, sealedBundle);
            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(this, PackageName + ".fileProvider", file);

            // From now on the new app is this phone in its groups: Family Lists must never sync again.
            NewApp.Moved = true;
            services.GetRequiredService<SyncScheduler>().SetForeground(false);
            FamilyLists.Device.BackgroundWork.BackgroundWork.SetEnabled(false);

            var result = new Intent();
            result.SetData(uri);
            result.AddFlags(ActivityFlags.GrantReadUriPermission);
            SetResult(Result.Ok, result);
            Finish();
        }
        catch (Exception ex) when (ex is not System.OperationCanceledException)
        {
            Android.Util.Log.Error("FamilyLists", $"Hand-over failed: {ex}");
            Cancel();
        }
    }

    private void Cancel()
    {
        SetResult(Result.Canceled);
        Finish();
    }

    private Task<bool> ConfirmAsync(string title, string message)
    {
        var done = new TaskCompletionSource<bool>();
        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle(title)!
            .SetMessage(message)!
            .SetPositiveButton("Move", (_, _) => done.TrySetResult(true))!
            .SetNegativeButton("Cancel", (_, _) => done.TrySetResult(false))!
            .SetOnCancelListener(new CancelListener(() => done.TrySetResult(false)))!
            .Show();
        return done.Task;
    }

    private Task AlertAsync(string title, string message)
    {
        var done = new TaskCompletionSource();
        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle(title)!
            .SetMessage(message)!
            .SetPositiveButton("OK", (_, _) => done.TrySetResult())!
            .SetOnCancelListener(new CancelListener(() => done.TrySetResult()))!
            .Show();
        return done.Task;
    }

    private sealed class CancelListener(Action onCancel) : Java.Lang.Object, IDialogInterfaceOnCancelListener
    {
        public void OnCancel(IDialogInterface? dialog) => onCancel();
    }
}
