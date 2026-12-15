using System.IO;
using System.Windows;
using System.Windows.Controls;
using HarnessPortable.Windows.Models;
using HarnessPortable.Windows.Services;
using WpfOpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace HarnessPortable.Windows;

public partial class DirectConnectionWindow : Window
{
    public string Url { get; private set; } = "";
    public string AuthMode { get; private set; } = LocalNssmAuth.ModeNone;
    public string LogPath { get; private set; } = "";
    public ConnectionPreference Preference { get; private set; } = new();
    public bool OpenAfterSave { get; private set; }
    public DirectConnectionWindow(string? url = null, ConnectionPreference? preference = null, string authMode = "none", string? logPath = null)
    {
        InitializeComponent(); AppTheme.Track(this);
        UrlBox.Text = url ?? ""; NameBox.Text = preference?.Name ?? ""; GroupBox.Text = preference?.Group ?? "";
        FavoriteBox.IsChecked = preference?.Favorite == true;
        AuthBox.SelectedIndex = authMode switch
        {
            LocalNssmAuth.ModeNssm => 1,
            LocalNssmAuth.ModeLog => 2,
            _ => 0,
        };
        LogPathBox.Text = string.IsNullOrWhiteSpace(logPath) ? LocalNssmAuth.DefaultLogPath : logPath.Trim();
        UpdateLogPathVisibility();
        Hint.Text = "修改仅影响此连接，下次打开网页生效。";
    }
    private void AuthBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateLogPathVisibility();
    private void UpdateLogPathVisibility()
    {
        if (LogPathPanel is null) return;
        var isLog = (AuthBox.SelectedItem as ComboBoxItem)?.Tag as string == LocalNssmAuth.ModeLog;
        LogPathPanel.Visibility = isLog ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ChooseLogPath_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new WpfOpenFileDialog
        {
            Title = "选择 dsh web 日志文件",
            Filter = "日志文件|*.log;*.txt|所有文件|*.*",
            CheckFileExists = false,
            Multiselect = false,
        };
        var current = LocalNssmAuth.ResolveLogPath(LogPathBox.Text);
        if (!string.IsNullOrWhiteSpace(current))
        {
            var directory = Path.GetDirectoryName(current);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                dialog.InitialDirectory = directory;
            }
            dialog.FileName = Path.GetFileName(current);
        }
        if (HarnessPortable.Windows.Automation.AutomationDialogs.ChooseFile(this, dialog) == true)
        {
            LogPathBox.Text = dialog.FileName;
        }
    }
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var url = ProfileStore.NormalizeUrl(UrlBox.Text);
        if (url is null) { Hint.Text = "请输入有效的 HTTP(S) 地址、IP 或机器名。"; return; }
        Url = url; AuthMode = (AuthBox.SelectedItem as ComboBoxItem)?.Tag as string ?? LocalNssmAuth.ModeNone;
        LogPath = AuthMode == LocalNssmAuth.ModeLog
            ? (string.IsNullOrWhiteSpace(LogPathBox.Text) ? LocalNssmAuth.DefaultLogPath : LogPathBox.Text.Trim())
            : "";
        Preference = new() { Name = NameBox.Text.Trim(), Group = GroupBox.Text.Trim(), Favorite = FavoriteBox.IsChecked == true };
        OpenAfterSave = (sender as FrameworkElement)?.Tag as string == "connect";
        DialogResult = true;
    }
}
