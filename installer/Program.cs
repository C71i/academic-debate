using Microsoft.Win32;
using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AcademicDebate.Setup;

internal static class Program
{
    private const string AppVersion = "0.10.14";
    private const string ProductName = "论室 · 学术 AI 讨论";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AcademicDebateRoom";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
        {
            var target = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(target);
            ExtractPayload(target);
            var executable = Path.Combine(target, "AcademicDebate.WinUI.exe");
            return File.Exists(executable) ? 0 : 2;
        }

        ApplicationConfiguration.Initialize();
        if (args.Any(arg => arg.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
            return Uninstall();

        Application.Run(new SetupForm());
        return 0;
    }

    internal static string DefaultInstallPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "论室");

    internal static string InstalledPath
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation") as string ?? "";
        }
    }

    internal static void Install(string target, bool desktopShortcut, bool startMenuShortcut, bool launch)
    {
        target = Path.GetFullPath(target.Trim());
        if (Process.GetProcessesByName("AcademicDebate.WinUI").Length > 0)
            throw new InvalidOperationException("论室仍在运行。请先关闭论室，再安装新版本。");
        var manifestPath = Path.Combine(target, "install.json");
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any() && !File.Exists(manifestPath))
            throw new InvalidOperationException("所选文件夹不是空文件夹，也不是已有的论室安装目录。请选择一个空文件夹。");

        if (File.Exists(manifestPath)) CreateUpgradeSnapshot();
        Directory.CreateDirectory(target);
        ExtractPayload(target);

        var executable = Path.Combine(target, "AcademicDebate.WinUI.exe");
        if (!File.Exists(executable)) throw new IOException("安装包不完整：缺少 AcademicDebate.WinUI.exe。");

        var installedSetupDirectory = Path.Combine(target, "Installer");
        Directory.CreateDirectory(installedSetupDirectory);
        var installedSetup = Path.Combine(installedSetupDirectory, "AcademicDebate.Setup.exe");
        var currentSetup = Environment.ProcessPath ?? throw new IOException("无法确定安装程序的位置。");
        if (!string.Equals(currentSetup, installedSetup, StringComparison.OrdinalIgnoreCase))
            File.Copy(currentSetup, installedSetup, true);

        CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "论室.lnk"), executable, target);
        if (!desktopShortcut)
            DeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "论室.lnk"));

        var startMenuDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "论室");
        var startMenuLink = Path.Combine(startMenuDirectory, "论室.lnk");
        if (startMenuShortcut)
        {
            Directory.CreateDirectory(startMenuDirectory);
            CreateShortcut(startMenuLink, executable, target);
        }
        else if (Directory.Exists(startMenuDirectory))
        {
            Directory.Delete(startMenuDirectory, true);
        }

        WriteManifest(target);
        RegisterUninstall(target, installedSetup, executable);
        if (launch) Process.Start(new ProcessStartInfo(executable) { WorkingDirectory = target, UseShellExecute = true });
    }

    private static int Uninstall()
    {
        var target = InstalledPath;
        if (!Directory.Exists(target) || !File.Exists(Path.Combine(target, "install.json")))
        {
            MessageBox.Show("未找到论室的安装记录。", "卸载论室", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }
        if (Process.GetProcessesByName("AcademicDebate.WinUI").Length > 0)
        {
            MessageBox.Show("请先关闭论室，然后重新运行卸载。", "卸载论室", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }
        if (MessageBox.Show("卸载论室？本地讨论数据和 API 密钥会保留。", "卸载论室", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return 0;

        DeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "论室.lnk"));
        var startMenuDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "论室");
        if (Directory.Exists(startMenuDirectory)) Directory.Delete(startMenuDirectory, true);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
        if (IsSafeInstallDirectory(target)) Directory.Delete(target, true);
        return 0;
    }

    private static void ExtractPayload(string target)
    {
        using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("AcademicDebate.Payload.zip")
            ?? throw new InvalidOperationException("安装包缺少应用载荷。请重新生成安装程序。");
        using var archive = new ZipArchive(payload, ZipArchiveMode.Read);
        var root = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name)) continue;
            var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("安装包包含无效路径。");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, true);
        }
    }

    private static void CreateShortcut(string path, string executable, string workingDirectory)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows 快捷方式组件不可用。");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(path);
        shortcut.TargetPath = executable;
        shortcut.WorkingDirectory = workingDirectory;
        shortcut.IconLocation = $"{executable},0";
        shortcut.Description = ProductName;
        shortcut.Save();
        Marshal.FinalReleaseComObject(shortcut);
        Marshal.FinalReleaseComObject(shell);
    }

    private static void WriteManifest(string target)
    {
        File.WriteAllText(Path.Combine(target, "install.json"), JsonSerializer.Serialize(new
        {
            product = ProductName,
            version = AppVersion,
            data_directory = ResolveDataDirectory(),
            installed_at = DateTimeOffset.Now
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string ResolveDataDirectory()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcademicDebateRoom-location.json");
        var roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AcademicDebateRoom-location.json");
        foreach (var path in new[] { local, roaming })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var value = JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("data_dir").GetString();
                if (!string.IsNullOrWhiteSpace(value) && Directory.Exists(value)) return Path.GetFullPath(value);
            }
            catch
            {
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcademicDebateRoom");
    }

    private static void CreateUpgradeSnapshot()
    {
        var dataDirectory = ResolveDataDirectory();
        var database = Path.Combine(dataDirectory, "room.sqlite3");
        if (!File.Exists(database)) return;
        var safetyDirectory = Path.Combine(dataDirectory, "upgrade-safety");
        Directory.CreateDirectory(safetyDirectory);
        var snapshot = Path.Combine(safetyDirectory, $"room-before-v{AppVersion}-{DateTime.Now:yyyyMMdd-HHmmss}.sqlite3");
        File.Copy(database, snapshot, false);
        foreach (var old in Directory.EnumerateFiles(safetyDirectory, "room-before-*.sqlite3")
                     .Select(path => new FileInfo(path))
                     .OrderByDescending(file => file.LastWriteTimeUtc)
                     .Skip(5))
            old.Delete();
    }

    private static void RegisterUninstall(string target, string setup, string executable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", ProductName);
        key.SetValue("DisplayVersion", AppVersion);
        key.SetValue("Publisher", "论室");
        key.SetValue("InstallLocation", target);
        key.SetValue("DisplayIcon", executable);
        key.SetValue("UninstallString", $"\"{setup}\" --uninstall");
        key.SetValue("QuietUninstallString", $"\"{setup}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static bool IsSafeInstallDirectory(string target)
    {
        var full = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar);
        var protectedPaths = new[]
        {
            Path.GetPathRoot(full),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        return full.Length > 10 && protectedPaths.All(path => !string.Equals(full, path?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));
    }

    private static void DeleteFile(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}

internal sealed class SetupForm : Form
{
    private readonly TextBox _path = new() { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 10), Text = Program.InstalledPath is { Length: > 0 } installed ? installed : Program.DefaultInstallPath };
    private readonly CheckBox _desktop = new() { Text = "创建桌面快捷方式", Checked = true, AutoSize = true };
    private readonly CheckBox _startMenu = new() { Text = "创建开始菜单快捷方式", Checked = true, AutoSize = true };
    private readonly CheckBox _launch = new() { Text = "安装完成后启动论室", Checked = true, AutoSize = true };
    private readonly Button _install = new() { Text = "安装", Width = 112, Height = 38 };
    private readonly ProgressBar _progress = new() { Style = ProgressBarStyle.Marquee, Visible = false, Width = 180, Height = 4 };

    public SetupForm()
    {
        Text = "安装论室";
        ClientSize = new Size(720, 540);
        MinimumSize = new Size(640, 460);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(244, 247, 246);
        Font = new Font("Microsoft YaHei UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AcceptButton = _install;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 122));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
        Controls.Add(root);

        var header = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(24, 67, 63), Padding = new Padding(30, 24, 30, 20) };
        var mark = new Label { Text = "论室", ForeColor = Color.White, Font = new Font("Microsoft YaHei UI", 25, FontStyle.Bold), AutoSize = true, Location = new Point(28, 22) };
        var subtitle = new Label { Text = "学术 AI 讨论桌面应用", ForeColor = Color.FromArgb(214, 232, 228), Font = new Font("Microsoft YaHei UI", 10), AutoSize = true, Location = new Point(31, 72) };
        var version = new Label { Text = $"v{Application.ProductVersion.Split('+')[0]}", ForeColor = Color.FromArgb(183, 214, 207), Font = new Font("Segoe UI", 9), AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Right, Location = new Point(624, 31) };
        header.Controls.AddRange([mark, subtitle, version]);
        root.Controls.Add(header, 0, 0);

        var surface = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(32, 22, 32, 12),
            BackColor = Color.FromArgb(244, 247, 246),
            ColumnCount = 1,
            RowCount = 5,
            Margin = Padding.Empty
        };
        surface.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        surface.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        surface.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        surface.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        surface.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(surface, 0, 1);

        var title = new Label { Text = "选择安装位置", Font = new Font("Microsoft YaHei UI", 15, FontStyle.Bold), ForeColor = Color.FromArgb(30, 47, 45), AutoSize = true, Dock = DockStyle.Top };
        surface.Controls.Add(title, 0, 0);
        var pathRow = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 10, 0, 6), ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        pathRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var browse = new Button { Text = "浏览…", Dock = DockStyle.Fill, Margin = new Padding(8, 0, 0, 0) };
        browse.Click += (_, _) => Browse();
        pathRow.Controls.Add(_path, 0, 0);
        pathRow.Controls.Add(browse, 1, 0);
        surface.Controls.Add(pathRow, 0, 1);

        var note = new Label { Text = "安装目录必须为空，或为已经安装的论室目录。", AutoSize = true, ForeColor = Color.FromArgb(83, 101, 98), Dock = DockStyle.Top };
        surface.Controls.Add(note, 0, 2);

        var options = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(0, 16, 0, 8), WrapContents = false };
        options.Controls.AddRange([_desktop, _startMenu, _launch]);
        surface.Controls.Add(options, 0, 3);
        var notice = new Label { Text = "升级安装会保留聊天数据，并在数据目录创建数据库快照。请先关闭正在运行的论室。", AutoSize = true, ForeColor = Color.FromArgb(83, 101, 98), Dock = DockStyle.Top };
        surface.Controls.Add(notice, 0, 4);

        var footer = new Panel { Dock = DockStyle.Fill, Padding = new Padding(32, 12, 32, 12), BackColor = Color.FromArgb(244, 247, 246) };
        root.Controls.Add(footer, 0, 2);
        _install.BackColor = Color.FromArgb(40, 122, 120);
        _install.ForeColor = Color.White;
        _install.FlatStyle = FlatStyle.Flat;
        _install.FlatAppearance.BorderSize = 0;
        _install.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        _install.Location = new Point(576, 12);
        _install.Click += async (_, _) => await InstallAsync();
        var cancel = new Button { Text = "取消", Width = 92, Height = 38, Anchor = AnchorStyles.Right | AnchorStyles.Top, Location = new Point(476, 12) };
        cancel.Click += (_, _) => Close();
        _progress.Location = new Point(0, 28);
        footer.Controls.AddRange([_progress, cancel, _install]);
        Load += (_, _) =>
        {
            var working = Screen.FromControl(this).WorkingArea;
            Width = Math.Min(Width, working.Width - 40);
            Height = Math.Min(Height, working.Height - 40);
            Location = new Point(working.Left + (working.Width - Width) / 2, working.Top + (working.Height - Height) / 2);
        };
    }

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog { Description = "选择论室的安装文件夹", UseDescriptionForTitle = true, SelectedPath = _path.Text };
        if (dialog.ShowDialog(this) == DialogResult.OK) _path.Text = dialog.SelectedPath;
    }

    private async Task InstallAsync()
    {
        if (string.IsNullOrWhiteSpace(_path.Text)) return;
        SetBusy(true);
        try
        {
            await Task.Run(() => Program.Install(_path.Text, _desktop.Checked, _startMenu.Checked, _launch.Checked));
            MessageBox.Show("论室安装完成。", "安装完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "安装失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _progress.Visible = busy;
        _path.Enabled = !busy;
        _desktop.Enabled = !busy;
        _startMenu.Enabled = !busy;
        _launch.Enabled = !busy;
        _install.Enabled = !busy;
        _install.Text = busy ? "正在安装…" : "安装";
    }
}
