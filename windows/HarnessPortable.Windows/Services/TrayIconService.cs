using System.Drawing;
using System.Windows.Forms;

namespace HarnessPortable.Windows.Services;

/// <summary>
/// Tray icon for the operations that must stay reachable when the main window is
/// closed, minimized, or — as the 2.6.5 tab regression showed — not usable at
/// all. The update entry therefore never goes through the management view: it
/// talks to <see cref="UpdateService"/> directly and reports through balloon
/// tips, so a broken window can no longer lock the user out of updating.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    public sealed record TrayAction(string Id,string Label,Func<Task> RunAsync,bool SeparatorBefore=false,bool VersionBefore=false);
    public IReadOnlyList<TrayAction> Actions { get; }
    private readonly AppServices _services;
    private readonly NotifyIcon _icon;
    private readonly Action _showMainWindow;
    private readonly Action _showManagement;
    private readonly Action _exit;
    private readonly ToolStripMenuItem _versionItem;
    private readonly ToolStripMenuItem _updateItem;
    private bool _updateRunning;
    private DateTime _lastProgressBalloon = DateTime.MinValue;
    private int _lastProgressPercent = -100;

    public TrayIconService(AppServices services, Action showMainWindow, Action showManagement, Action exit)
    {
        _services = services;
        _showMainWindow = showMainWindow;
        _showManagement = showManagement;
        _exit = exit;

        Actions = [
            new("tray.open","打开 Harness Portable",()=>{_showMainWindow();return Task.CompletedTask;}),
            new("tray.settings","管理 / 设置",()=>{_showManagement();return Task.CompletedTask;}),
            new("tray.update","检测并更新",CheckAndUpdateAsync,true,true),
            new("tray.exit","退出",()=>{_exit();return Task.CompletedTask;},true)
        ];
        _versionItem = new ToolStripMenuItem { Enabled = false };
        ToolStripMenuItem? updateItem=null;
        var menu = new ContextMenuStrip();
        foreach(var action in Actions)
        {
            if(action.SeparatorBefore)menu.Items.Add(new ToolStripSeparator());
            if(action.VersionBefore)menu.Items.Add(_versionItem);
            var item=new ToolStripMenuItem(action.Label){Name=action.Id};
            item.Click+=async(_,_)=>await action.RunAsync();
            if(action.Id=="tray.update")updateItem=item;
            menu.Items.Add(item);
        }
        _updateItem=updateItem!;

        _icon = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "Harness Portable",
            Visible = true,
            ContextMenuStrip = menu,
        };

        _icon.DoubleClick += async (_, _) => await Actions[0].RunAsync();

        _services.Updates.StateChanged += OnUpdateStateChanged;
        RefreshUpdateItems();
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var info = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/HarnessPortable.Ui.Wpf;component/Assets/HarnessPortable.ico"));
            if (info?.Stream is not null)
            {
                return new Icon(info.Stream);
            }
        }
        catch
        {
            // Fall back to the generic application icon.
        }

        return SystemIcons.Application;
    }

    private void OnUpdateStateChanged()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            RefreshUpdateItems();
        }
        else
        {
            dispatcher.BeginInvoke(RefreshUpdateItems);
        }
    }

    /// <summary>
    /// Keeps the two entries in step with the update state: the version line
    /// doubles as the deployment label (which is exactly what decides whether an
    /// in-app update is possible at all), and the action becomes "install X" once
    /// a newer release is known.
    /// </summary>
    private void RefreshUpdateItems()
    {
        var updates = _services.Updates;
        _versionItem.Text = $"当前版本 {updates.CurrentVersion}（{updates.DeploymentLabel}）";
        _updateItem.Enabled = !updates.Busy && !_updateRunning;
        _updateItem.Text = updates.Busy
            ? updates.Status
            : updates.CanApply && updates.AvailableVersion is { } available
                ? $"安装 {available} 并重启"
                : "检测并更新";

        // Persistent progress readout: NotifyIcon.Text is capped at 63 characters.
        var tip = updates.Busy ? $"Harness Portable · {updates.Status}" : "Harness Portable";
        _icon.Text = tip.Length <= 63 ? tip : tip[..60] + "…";

        ReportDownloadProgress(updates);
    }

    /// <summary>
    /// A tray context menu closes the moment its item is clicked, so its text can
    /// never carry the progress. The tooltip above always can, and the balloon is
    /// re-shown as the percentage moves instead of only once at the start.
    /// </summary>
    private void ReportDownloadProgress(UpdateService updates)
    {
        if (!updates.Busy || updates.Progress <= 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (updates.Progress < _lastProgressPercent + 5 &&
            now - _lastProgressBalloon < TimeSpan.FromSeconds(4))
        {
            return;
        }

        _lastProgressPercent = updates.Progress;
        _lastProgressBalloon = now;
        ShowBalloon($"正在下载更新 {updates.Progress}%", "下载完成后会自动重启。", 3000);
    }

    public async Task CheckAndUpdateAsync()
    {
        if (_updateRunning)
        {
            return;
        }

        _updateRunning = true;
        _lastProgressPercent = -100;
        _lastProgressBalloon = DateTime.MinValue;
        RefreshUpdateItems();

        try
        {
            var url = UpdateSelection.From(_services.Settings.Load()).Url();

            if (!_services.Updates.CanApply)
            {
                await _services.Updates.CheckAsync(url);

                if (!_services.Updates.CanApply)
                {
                    // Nothing to install: the status explains why (already newest,
                    // this build cannot self-update, or the source failed).
                    ShowBalloon("检查更新", _services.Updates.Status, 8000);
                    return;
                }

                ShowBalloon(
                    $"发现新版本 {_services.Updates.AvailableVersion}",
                    "正在下载并安装，完成后会自动重启。",
                    8000);
            }
            else
            {
                ShowBalloon(
                    $"正在安装 {_services.Updates.AvailableVersion}",
                    "下载完成后会自动重启。",
                    8000);
            }

            await _services.Updates.ApplyAsync(url);

            // A successful apply restarts the app, so reaching this line means it
            // did not happen; surface whatever the service reported.
            ShowBalloon("更新未完成", _services.Updates.Status, 8000);
        }
        catch (Exception ex)
        {
            ShowBalloon("检查更新失败", ex.Message, 8000);
        }
        finally
        {
            _updateRunning = false;
            RefreshUpdateItems();
        }
    }

    public void ShowBalloon(string title, string text, int timeoutMs = 4000)
    {
        _icon.BalloonTipTitle = title;
        _icon.BalloonTipText = text;
        _icon.BalloonTipIcon = ToolTipIcon.Info;
        _icon.ShowBalloonTip(timeoutMs);
    }

    public void Dispose()
    {
        _services.Updates.StateChanged -= OnUpdateStateChanged;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
