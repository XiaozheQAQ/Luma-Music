using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace winuitest.Services;

internal sealed record UpdateInstallation(string? Folder, string? Explanation)
{
    private const string UpgradeCode = "{7EFC0CA9-A4B3-45CB-AB11-C7F1B35E22AF}";
    private const uint UserUnmanaged = 2;
    private const int NoPackage = 15700;
    private const int NoMoreItems = 259;

    internal static UpdateInstallation Detect(Version version)
    {
        uint length = 0;
        if (GetCurrentPackageFullName(ref length, IntPtr.Zero) != NoPackage)
            return new(null, "此应用具有 Windows 包标识。请通过原 MSIX 分发渠道更新，或查看 GitHub 发行版。");
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || RuntimeInformation.OSArchitecture != Architecture.X64)
            return new(null, "应用内安装仅支持 x64 Windows 上的 x64 MSI，请查看 GitHub 发行版。");
        if (Environment.ProcessPath is not string executable ||
            !string.Equals(Path.GetFileName(executable), "LumaMusic.exe", StringComparison.OrdinalIgnoreCase))
            return Unsupported();
        var folder = Path.GetDirectoryName(executable);

        for (uint index = 0; ; index++)
        {
            var product = new StringBuilder(39);
            var result = MsiEnumRelatedProducts(UpgradeCode, 0, index, product);
            if (result == NoMoreItems) return Unsupported();
            if (result != 0) return new(null, "无法读取 Windows Installer 注册信息，请查看 GitHub 发行版。");
            var code = product.ToString();
            if (ReadProduct(code, "State") != "5" || ReadProduct(code, "VersionString") != version.ToString()) continue;
            var installed = ReadProduct(code, "InstallLocation");
            if (!string.IsNullOrEmpty(installed) && Path.IsPathFullyQualified(installed) &&
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installed)), folder, StringComparison.OrdinalIgnoreCase))
                return new(folder, null);
        }
    }

    private static UpdateInstallation Unsupported() =>
        new(null, "当前副本未匹配到本用户已注册的 MSI 安装。便携版请查看 GitHub 发行版并按原方式更新。");

    private static string? ReadProduct(string code, string property)
    {
        uint length = 32768;
        var value = new StringBuilder((int)length);
        return MsiGetProductInfoEx(code, null, UserUnmanaged, property, value, ref length) == 0 ? value.ToString() : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint length, IntPtr name);

    [DllImport("msi.dll", EntryPoint = "MsiEnumRelatedProductsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiEnumRelatedProducts(string upgradeCode, uint reserved, uint index, StringBuilder product);

    [DllImport("msi.dll", EntryPoint = "MsiGetProductInfoExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiGetProductInfoEx(string product, string? sid, uint context, string property, StringBuilder value, ref uint length);
}

internal static class MsiUpdateInstaller
{
    // A one-shot Windows PowerShell process keeps the MSI read-locked, waits for
    // Luma to finish its normal shutdown, and reports Windows Installer's result.
    // The script is fixed; all values are passed as data via the child environment.
    private const string InstallScript = """
        $ErrorActionPreference = 'Stop'
        $msi = $env:LUMA_UPDATE_MSI
        $log = [IO.Path]::Combine([IO.Path]::GetDirectoryName($msi), 'install.log')
        $message = $null
        $stream = $null
        $accepted = $false
        try {
            $parentProcess = [Diagnostics.Process]::GetProcessById([int]$env:LUMA_UPDATE_PARENT)
            $null = $parentProcess.Handle
            $ready = [Threading.EventWaitHandle]::OpenExisting($env:LUMA_UPDATE_EVENT + '-ready')
            $commit = [Threading.EventWaitHandle]::OpenExisting($env:LUMA_UPDATE_EVENT + '-commit')
            $cancel = [Threading.EventWaitHandle]::OpenExisting($env:LUMA_UPDATE_EVENT + '-cancel')
            $stream = [IO.File]::Open($msi, 'Open', 'Read', 'Read')
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
            finally { $sha.Dispose() }
            if ($actual -cne $env:LUMA_UPDATE_HASH) { throw 'SHA-256 mismatch' }
            $null = $ready.Set()
            $deadline = [Diagnostics.Stopwatch]::StartNew()
            $decision = [Threading.WaitHandle[]]@($cancel, $commit)
            while ($true) {
                $result = [Threading.WaitHandle]::WaitAny($decision, 250)
                if ($result -eq 0) { return }
                if ($result -eq 1) { break }
                if ($parentProcess.HasExited -or $deadline.Elapsed.TotalSeconds -ge 45) { return }
            }
            $accepted = $true
            if (-not $parentProcess.WaitForExit(30000)) {
                $message = 'Luma Music 未能退出。请关闭应用后重新检查更新。'
                return
            }
            $start = New-Object Diagnostics.ProcessStartInfo
            $start.FileName = [IO.Path]::Combine([Environment]::SystemDirectory, 'msiexec.exe')
            $start.Arguments = '/i "' + $msi + '" /L*v "' + $log + '" REBOOT=ReallySuppress INSTALLFOLDER="' + $env:LUMA_UPDATE_FOLDER + '"'
            $start.UseShellExecute = $false
            $installer = [Diagnostics.Process]::Start($start)
            try {
                $installer.WaitForExit()
                switch ($installer.ExitCode) {
                    0 { }
                    3010 { $message = '更新已安装。请重启 Windows 后再打开 Luma Music。' }
                    1641 { $message = '更新已安装，Windows 正在重启。' }
                    1602 { $message = '已取消安装。可从开始菜单打开 Luma Music 并重新检查更新。' }
                    1618 { $message = '另一个 Windows Installer 安装正在运行。请等它完成后重试。' }
                    default { $message = 'Windows Installer 错误 ' + $installer.ExitCode + '。请关闭其他 Luma Music 窗口后重试，或从 GitHub 下载 MSI 手动安装。' }
                }
            } finally { $installer.Dispose() }
        } catch {
            if ($accepted) { $message = '无法完成更新。请重新打开 Luma Music 后重试，或从 GitHub 下载 MSI 手动安装。' }
        } finally {
            if ($stream) { $stream.Dispose() }
            try { [IO.File]::Delete($msi) } catch {}
            if ($message) {
                if ([IO.File]::Exists($log)) { $message += [Environment]::NewLine + '安装日志：' + $log }
                Add-Type -AssemblyName System.Windows.Forms
                $null = [Windows.Forms.MessageBox]::Show($message, 'Luma Music 更新')
            } else {
                try {
                    [IO.File]::Delete($log)
                    [IO.Directory]::Delete([IO.Path]::GetDirectoryName($msi))
                } catch {}
            }
        }
        """;

    internal static async Task<PreparedInstall> PrepareAsync(string path, byte[] hash, string folder, CancellationToken token)
    {
        var eventName = "Local\\LumaMusicUpdate-" + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, eventName + "-ready");
        var commit = new EventWaitHandle(false, EventResetMode.ManualReset, eventName + "-commit");
        EventWaitHandle? cancel = null;
        try
        {
            cancel = new EventWaitHandle(false, EventResetMode.ManualReset, eventName + "-cancel");
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.SystemDirectory
            };
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes(InstallScript)) })
                start.ArgumentList.Add(argument);
            start.Environment["LUMA_UPDATE_PARENT"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["LUMA_UPDATE_EVENT"] = eventName;
            start.Environment["LUMA_UPDATE_MSI"] = path;
            start.Environment["LUMA_UPDATE_HASH"] = Convert.ToHexString(hash);
            start.Environment["LUMA_UPDATE_FOLDER"] = folder;
            var process = Process.Start(start) ?? throw new UpdateException("无法启动更新安装程序。");
            var prepared = new PreparedInstall(process, commit, cancel);
            try
            {
                var clock = Stopwatch.StartNew();
                while (!ready.WaitOne(0))
                {
                    if (process.HasExited || clock.Elapsed > TimeSpan.FromSeconds(30))
                        throw new UpdateException("无法准备 Windows Installer 或重新验证安装包。请重试，或在 GitHub 手动下载安装。");
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                return prepared;
            }
            catch
            {
                await prepared.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            cancel?.Dispose();
            commit.Dispose();
            throw;
        }
    }

    internal sealed class PreparedInstall(Process process, EventWaitHandle commit, EventWaitHandle cancel) : IAsyncDisposable
    {
        private bool _committed;

        internal bool Commit() => _committed = !process.HasExited && commit.Set();

        public async ValueTask DisposeAsync()
        {
            using (process)
            using (commit)
            using (cancel)
            {
                if (_committed || process.HasExited) return;
                cancel.Set();
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                catch (OperationCanceledException) { }
            }
        }
    }
}
