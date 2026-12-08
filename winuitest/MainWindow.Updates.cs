using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using winuitest.Services;

namespace winuitest;

public sealed partial class MainWindow
{
    private readonly HttpClient _updateHttp = UpdateService.CreateClient();
    private readonly CancellationTokenSource _updateLifetime = new();
    private Version? _updateVersion;
    private UpdateRelease? _updateRelease;
    private UpdateInstallation? _updateInstallation;
    private CancellationTokenSource? _updateDownload;
    private CancellationTokenSource? _automaticUpdateCheck;
    private bool _updateSettingsReady;
    private bool _updateBusy;
    private bool _updateChecked;

    private void InitializeUpdates()
    {
        var fileVersion = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if (fileVersion?.EndsWith(".0", StringComparison.Ordinal) == true)
            _updateVersion = UpdateService.ParseVersion(fileVersion[..^2]);
        UpdateVersionText.Text = _updateVersion is { } version ? $"当前版本 {version}" : "当前版本未知";
        UpdateReleaseLink.NavigateUri = UpdateService.LatestPage;
        AutomaticUpdateSwitch.IsOn = _library.AutomaticallyCheckForUpdates;
        UpdateStatus.Text = IdleUpdateStatus;
        _updateSettingsReady = true;
    }

    private string IdleUpdateStatus => _library.AutomaticallyCheckForUpdates
        ? "启动后在后台检查，每 24 小时最多一次。"
        : "自动检查已关闭，仍可手动检查。";

    private void AutomaticUpdateSwitch_Toggled(object sender, RoutedEventArgs args)
    {
        if (!_updateSettingsReady || _closed) return;
        _library.AutomaticallyCheckForUpdates = AutomaticUpdateSwitch.IsOn;
        if (!AutomaticUpdateSwitch.IsOn) _automaticUpdateCheck?.Cancel();
        if (!_updateChecked && !_updateBusy) UpdateStatus.Text = IdleUpdateStatus;
    }

    private async Task CheckForUpdatesAfterStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8), _updateLifetime.Token);
            if (!_closed && !_updateChecked) await CheckForUpdatesAsync(automatic: true);
        }
        catch (OperationCanceledException) { }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs args) => await CheckForUpdatesAsync(automatic: false);

    private async Task CheckForUpdatesAsync(bool automatic, UpdateService? service = null)
    {
        if (_closed || _updateBusy || (automatic && !_library.AutomaticallyCheckForUpdates)) return;
        if (_updateVersion is not Version version)
        {
            UpdateStatus.Text = "无法识别当前应用版本，请查看 GitHub 发行版。";
            return;
        }
        using var automaticCheck = automatic ? CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token) : null;
        _automaticUpdateCheck = automaticCheck;
        var token = automaticCheck?.Token ?? _updateLifetime.Token;
        SetUpdateBusy(true);
        try
        {
            if (!await Task.Run(() => _library.RecordUpdateCheckAsync(automatic, DateTimeOffset.UtcNow, token), token)) return;
            token.ThrowIfCancellationRequested();
            _updateChecked = true;
            _updateRelease = null;
            _updateInstallation = null;
            UpdateDetails.Visibility = Visibility.Collapsed;
            UpdateReleaseLink.NavigateUri = UpdateService.LatestPage;
            UpdateStatus.Text = "正在检查更新…";
            service ??= new UpdateService(_updateHttp);
            var release = await Task.Run(() => service.CheckAsync(version, token), token);
            if (_closed) return;
            token.ThrowIfCancellationRequested();
            if (release is null)
            {
                UpdateStatus.Text = "GitHub 目前没有公开的稳定发行版。";
                return;
            }
            _updateRelease = release;
            UpdateReleaseLink.NavigateUri = release.Page;
            UpdateNotes.Text = string.IsNullOrWhiteSpace(release.Notes) ? "此版本未提供发行说明。" : release.Notes;
            UpdateDetails.Visibility = Visibility.Visible;
            if (release.Version <= version)
            {
                UpdateStatus.Text = release.Version == version
                    ? "当前已是最新稳定版。"
                    : $"当前版本 {version} 高于 GitHub 最新稳定版 {release.Version}。";
                return;
            }
            _updateInstallation = await Task.Run(() => UpdateInstallation.Detect(version), token);
            if (_closed) return;
            token.ThrowIfCancellationRequested();
            UpdateStatus.Text = $"发现新版本 {release.Version}。 " +
                string.Join(" ", new[] { _updateInstallation.Explanation, release.InstallerError }.OfType<string>());
            if (automatic) ShowToast($"发现 Luma Music {release.Version}，可在设置中查看。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_closed) UpdateStatus.Text = IdleUpdateStatus;
        }
        catch (Exception error)
        {
            if (!_closed) UpdateStatus.Text = UpdateError(error, downloading: false);
        }
        finally
        {
            _automaticUpdateCheck = null;
            if (!_closed) SetUpdateBusy(false);
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || _updateBusy || _updateVersion is not Version version ||
            _updateRelease is not { Installer: { } asset } release || _updateInstallation?.Folder is null) return;
        SetUpdateBusy(true);
        string? directory = null;
        string? path = null;
        var handedOff = false;
        using var download = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        try
        {
            var confirmation = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = $"安装 Luma Music {release.Version}？",
                Content = "下载和校验期间可以继续播放。准备完成后，Luma Music 将保存播放进度并退出，再打开 Windows Installer。安装包未签名，Windows 可能显示未知发布者提示。",
                PrimaryButtonText = "下载并安装",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await confirmation.ShowAsync() != ContentDialogResult.Primary || _closed) return;
            _updateDownload = download;
            CancelUpdateButton.Visibility = Visibility.Visible;
            UpdateStatus.Text = $"正在下载并校验 {release.Version}…";
            var token = download.Token;
            var service = new UpdateService(_updateHttp);
            var installation = await Task.Run(() => UpdateInstallation.Detect(version), token);
            _updateInstallation = installation;
            if (installation.Folder is not string folder) throw new UpdateException(installation.Explanation!);
            await using var prepared = await Task.Run(async () =>
            {
                directory = Directory.CreateTempSubdirectory("LumaMusic-Update-").FullName;
                path = Path.Combine(directory, "update.msi");
                await service.DownloadAsync(asset, path, token);
                return await MsiUpdateInstaller.PrepareAsync(path, asset.Sha256, folder, token);
            }, token);
            if (_closed || token.IsCancellationRequested) return;
            handedOff = prepared.Commit();
            if (!handedOff) throw new UpdateException("无法将更新交给 Windows Installer，请重试。");
            Close();
        }
        catch (Exception error)
        {
            if (!_closed)
                UpdateStatus.Text = download.IsCancellationRequested ? "已取消下载，可重新下载并安装。" : UpdateError(error, downloading: true);
        }
        finally
        {
            _updateDownload = null;
            if (!handedOff && directory is not null)
            {
                if (path is not null) UpdateService.TryDelete(path);
                try { Directory.Delete(directory); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (!_closed)
            {
                CancelUpdateButton.Visibility = Visibility.Collapsed;
                SetUpdateBusy(false);
            }
        }
    }

    private void CancelUpdate_Click(object sender, RoutedEventArgs args) => _updateDownload?.Cancel();

    private void SetUpdateBusy(bool busy)
    {
        _updateBusy = busy;
        CheckUpdateButton.IsEnabled = !busy;
        InstallUpdateButton.IsEnabled = !busy;
        InstallUpdateButton.Visibility = _updateRelease?.Installer is not null && _updateInstallation?.Folder is not null
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string UpdateError(Exception error, bool downloading) => error switch
    {
        UpdateException update => update.Message,
        OperationCanceledException => "访问 GitHub 超时，请检查网络后重试。",
        HttpRequestException http when http.StatusCode is { } code => $"GitHub 请求失败（HTTP {(int)code}），请稍后重试。",
        HttpRequestException => "无法连接 GitHub，请检查网络后重试。",
        HttpIOException => "GitHub 连接中断，请检查网络后重试。",
        System.Text.Json.JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException when !downloading =>
            "无法解析 GitHub 发行版数据，请稍后重试或查看 GitHub。",
        IOException or UnauthorizedAccessException or Win32Exception when downloading =>
            "无法保存下载或启动安装程序，请检查磁盘空间和权限后重试。",
        _ => "更新操作失败，请重试或在 GitHub 查看发行版。"
    };

    private void DisposeUpdates()
    {
        _updateLifetime.Cancel();
        _updateHttp.Dispose();
        _updateLifetime.Dispose();
    }
}
