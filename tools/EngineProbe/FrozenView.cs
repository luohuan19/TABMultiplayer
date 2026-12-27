// Standalone offline viewer. Only the isolated child loads the game.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class FrozenView
{
    const string Launcher = "They Are Billions Unofficial Multiplayer Mod.exe";
    const string Mod = "TABMP.Multiplayer.dll";
    const string Usage = "FrozenView.exe --game-dir <游戏目录> --save <存档.zxsav> [--seconds 0..3600] [--compact]";
    const int MiB = 1024 * 1024;
    static readonly string Source = AppDomain.CurrentDomain.BaseDirectory;

    sealed class Request
    {
        public string Game, Save;
        public int Seconds;
        public bool Compact;

        public static Request Parse(string[] args)
        {
            var result = new Request();
            var seen = new HashSet<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string option = args[i];
                if (!seen.Add(option)) throw new ArgumentException(Usage);
                if (option == "--compact") { result.Compact = true; continue; }
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i])) throw new ArgumentException(Usage);
                switch (option)
                {
                    case "--game-dir": result.Game = args[i]; break;
                    case "--save": result.Save = args[i]; break;
                    case "--seconds":
                        if (!int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out result.Seconds) ||
                            result.Seconds > 3600)
                            throw new ArgumentException("时长须为 0 到 3600 秒的整数，0 表示不限时。");
                        break;
                    default: throw new ArgumentException(Usage);
                }
            }
            if (result.Game == null || result.Save == null) throw new ArgumentException(Usage);
            return result;
        }
    }

    static string GameFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请选择游戏安装目录。");
        string game = Path.GetFullPath(path);
        string exe = Path.Combine(game, "TheyAreBillions.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("游戏目录中没有 TheyAreBillions.exe。");
        // Same supported GOG executable as JoinRoom and TABMP.ModInfo.
        using (var md5 = MD5.Create())
        using (var input = File.OpenRead(exe))
            if (BitConverter.ToString(md5.ComputeHash(input)).Replace("-", "") != "9DE0E110979177FB693F9A99D4EFF8BD")
                throw new InvalidDataException("请选择 64 位 GOG 1.1.4 版游戏。");
        return game.TrimEnd('\\', '/') + "\\.";
    }

    // An older Mod would treat this as an ordinary recording. Inspect once
    // per process, then launch only copies of those exact bytes. Repeated
    // ReflectionOnlyLoad calls for one assembly can fail on .NET Framework.
    static byte[] inspected;
    static bool supported;
    static byte[] FrozenModule()
    {
        foreach (string name in new[] { Launcher, Mod, "0Harmony.dll", "Mono.Cecil.dll" })
            if (!File.Exists(Path.Combine(Source, name)))
                throw new FileNotFoundException("缺少 " + name + "，请完整解压只读验证包。");
        byte[] image = File.ReadAllBytes(Path.Combine(Source, Mod));
        if (inspected == null)
        {
            var assembly = Assembly.ReflectionOnlyLoad(image);
            inspected = image;
            supported = assembly.GetType("TABMP.MP.FrozenStats") != null;
        }
        else if (!inspected.SequenceEqual(image))
            throw new InvalidDataException("Mod 文件已更换，请关闭并重新打开只读查看器。");
        if (!supported) throw new InvalidDataException("这个 Mod 版本不支持只读查看，请使用同一套只读验证包。");
        return inspected;
    }

    static string CopySave(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请选择 .zxsav 存档。");
        path = Path.GetFullPath(path);
        string slot = Path.GetFileNameWithoutExtension(path);
        byte[] name = new UTF8Encoding(false, true).GetBytes(slot);
        if (!string.Equals(Path.GetExtension(path), ".zxsav", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(slot) || slot != slot.Trim() || slot.EndsWith(".", StringComparison.Ordinal) ||
            slot[0] == '\uFEFF' || name.Length > 247 || slot.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(slot.Split('.')[0].TrimEnd(), @"\A(CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException("请选择保留原文件名的 .zxsav 存档。");
        if (!File.Exists(path)) throw new FileNotFoundException("找不到所选存档，请重新选择。");
        if (File.Exists(Path.ChangeExtension(path, ".tabmp")))
            throw new InvalidDataException("发现同名 .tabmp 文件。只读查看仅支持单基地，请另选存档。");
        string checkPath = Path.ChangeExtension(path, ".zxcheck");
        if (!File.Exists(checkPath)) throw new FileNotFoundException("请将同名 .zxcheck 校验文件放回存档旁边。");

        // Hold both read handles throughout the copy. The slot is tied to
        // the native pair. Cloud downloads keep the exact TABMP_Rec stem.
        using (var save = File.OpenRead(path))
        using (var check = File.OpenRead(checkPath))
        {
            if (save.Length <= 0 || check.Length <= 0 || save.Length > 128 * MiB || check.Length > 128 * MiB ||
                save.Length + check.Length + name.Length > 256 * MiB - 288)
                throw new InvalidDataException("存档或校验文件为空或过大，请检查存档是否完整。");
            string start = Directory.CreateDirectory(Path.Combine(root, "start")).FullName;
            using (var output = new FileStream(Path.Combine(root, "slot.txt"), FileMode.CreateNew)) output.Write(name, 0, name.Length);
            using (var output = new FileStream(Path.Combine(start, "session.zxsav"), FileMode.CreateNew)) save.CopyTo(output);
            using (var output = new FileStream(Path.Combine(start, "session.zxcheck"), FileMode.CreateNew)) check.CopyTo(output);
            return start;
        }
    }

    static ProcessStartInfo OfflineStart(Request request, string game, string mod, string start)
    {
        // SaveFilter defaults to enabled in a fresh launcher directory.
        // No personal settings, seat ticket, multiplayer flags or bot.
        var info = new ProcessStartInfo {
            FileName = Path.Combine(mod, Launcher), WorkingDirectory = mod, UseShellExecute = false,
            Arguments = "--auto --unattended --woven --game-dir \"" + game + "\"" +
                " --window " + (request.Compact ? "800x600" : "1280x720") +
                " --instance frozen --bot-seed 451 --multicore --record --continue \"" + start +
                "\" --max-ticks 1 --ticks-per-frame 1 --no-draw-trace"
        };
        foreach (string key in new ArrayList(info.EnvironmentVariables.Keys))
            if (key.StartsWith("TABMP", StringComparison.OrdinalIgnoreCase)) info.EnvironmentVariables.Remove(key);
        info.EnvironmentVariables["TABMP_ENGINE_PROBE"] = "desktop-frozen";
        info.EnvironmentVariables["TABMP_FROZEN_SECONDS"] = request.Seconds.ToString(CultureInfo.InvariantCulture);
        return info;
    }

    static string ReportPath(string root) => Path.Combine(root, "start", "frozen.txt");

    static int Run(Request request, Action<string> status, Action<string> directory)
    {
        status("正在检查游戏版本、只读组件和存档…");
        string game = GameFolder(request.Game);
        byte[] image = FrozenModule();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) throw new IOException("找不到本地应用数据目录。");
        string root = Path.Combine(local, "TABMP", "frozen", Guid.NewGuid().ToString("N"));
        if (Directory.Exists(root)) throw new IOException("无法创建独立的运行目录。");
        string start = CopySave(request.Save, root);
        string mod = Directory.CreateDirectory(Path.Combine(root, "mod")).FullName;
        directory(root);
        foreach (string name in new[] { Launcher, "0Harmony.dll", "Mono.Cecil.dll" })
            File.Copy(Path.Combine(Source, name), Path.Combine(mod, name), false);
        using (var output = new FileStream(Path.Combine(mod, Mod), FileMode.CreateNew)) output.Write(image, 0, image.Length);

        using (var child = Process.Start(OfflineStart(request, game, mod, start)))
        {
            status("正在载入存档副本。进入后请移动镜头、拖动鼠标框选单位，按 Ctrl+Shift+Q 结束并生成报告。");
            child.WaitForExit();
            string report = ReportPath(root);
            if (child.ExitCode == 0 && File.Exists(report) && new FileInfo(report).Length <= 65536 &&
                File.ReadLines(report).FirstOrDefault() == "FROZEN OK")
            {
                status("只读验证完成。可打开报告查看帧率和交互记录。");
                return 0;
            }
            status("未完成验证，游戏退出码 " + child.ExitCode + "。请确认存档与校验文件来自同一次保存，文件名未改动。" +
                "请用 Ctrl+Shift+Q 正常退出。仍有问题可打开运行目录查看 mod\\logs。");
            return child.ExitCode == 0 ? 3 : child.ExitCode;
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Window());
            return 0;
        }
        try
        {
            return Run(Request.Parse(args), Console.Error.WriteLine, root => Console.Error.WriteLine("TABMP run " + root));
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    sealed class Window : Form
    {
        readonly TableLayoutPanel fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 7, AutoScroll = true };
        readonly TextBox game = new TextBox { Dock = DockStyle.Fill };
        readonly TextBox save = new TextBox { Dock = DockStyle.Fill };
        readonly CheckBox compact = new CheckBox { Text = "小窗口 800×600", AutoSize = true };
        readonly NumericUpDown seconds = new NumericUpDown { Maximum = 3600, Width = 80 };
        readonly Button run = ButtonFor("打开只读窗口");
        readonly Button report = ButtonFor("打开报告");
        readonly Button folder = ButtonFor("打开运行目录");
        readonly TextBox status = new TextBox { ReadOnly = true, Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
        string root;

        static Button ButtonFor(string text) => new Button { Text = text, AutoSize = true };
        static Label Caption(string text) => new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };
        static FlowLayoutPanel Row(params Control[] controls)
        {
            var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            row.Controls.AddRange(controls);
            return row;
        }

        internal Window()
        {
            Text = "TABMP · 离线只读查看器";
            Font = new Font("Microsoft YaHei UI", 10);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(710, 366);
            MinimumSize = new Size(600, 360);
            Padding = new Padding(16);
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            for (int i = 0; i < fields.RowCount - 1; ++i) fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            fields.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(fields);
            void Wide(int row, Control control)
            {
                fields.Controls.Add(control, 0, row);
                fields.SetColumnSpan(control, 3);
            }
            Wide(0, Caption("离线载入单基地存档副本。游戏时间停止，可移动镜头和框选单位，原存档保持不变。"));
            var chooseGame = ButtonFor("选择目录");
            chooseGame.Click += delegate {
                using (var picker = new FolderBrowserDialog { Description = "选择包含 TheyAreBillions.exe 的游戏目录", ShowNewFolderButton = false })
                    if (picker.ShowDialog(this) == DialogResult.OK) game.Text = picker.SelectedPath;
            };
            fields.Controls.Add(Caption("游戏目录"), 0, 1);
            fields.Controls.Add(game, 1, 1);
            fields.Controls.Add(chooseGame, 2, 1);
            var browse = ButtonFor("浏览文件");
            browse.Click += delegate { PickSave(null); };
            fields.Controls.Add(Caption("游戏存档"), 0, 2);
            fields.Controls.Add(save, 1, 2);
            fields.Controls.Add(browse, 2, 2);
            var local = ButtonFor("原版存档");
            var cloud = ButtonFor("已取回的云存档");
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            local.Click += delegate { PickSave(Path.Combine(documents, "My Games", "They Are Billions", "Saves")); };
            cloud.Click += delegate { PickSave(Path.Combine(documents, "TABMP", "CloudSaves")); };
            Wide(3, Row(local, cloud, Caption("云存档请选择 TABMP_Rec.zxsav。")));
            Wide(4, Row(Caption("查看时长"), seconds, Caption("秒，0 表示不限时"), compact));
            Wide(5, Row(run, report, folder));
            Wide(6, status);
            status.Text = "请保留同名 .zxcheck 校验文件。进入游戏后按 Ctrl+Shift+Q 结束验证并生成报告。";
            folder.Enabled = report.Enabled = false;
            folder.Click += delegate { Open(root); };
            report.Click += delegate { Open(ReportPath(root)); };
            run.Click += Start;
            AcceptButton = run;
            FormClosing += (sender, e) => {
                if (!fields.Enabled && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    status.Text = "请先在游戏窗口按 Ctrl+Shift+Q 结束验证，等待报告生成后再关闭。";
                }
            };
        }

        void PickSave(string path)
        {
            if (path != null && !Directory.Exists(path))
            {
                status.Text = "找不到 " + path + "。请选择“浏览文件”查看其他目录。";
                return;
            }
            using (var picker = new OpenFileDialog {
                Title = "选择保留同名 .zxcheck 文件的单基地存档", Filter = "游戏存档 (*.zxsav)|*.zxsav",
                InitialDirectory = path ?? "", RestoreDirectory = true
            })
                if (picker.ShowDialog(this) == DialogResult.OK) save.Text = picker.FileName;
        }

        void Open(string path)
        {
            try { using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { } }
            catch (Exception error) { status.Text = "无法打开 " + path + "。" + error.Message; }
        }

        async void Start(object sender, EventArgs e)
        {
            var request = new Request {
                Game = game.Text.Trim().Trim('"'), Save = save.Text.Trim().Trim('"'),
                Seconds = (int)seconds.Value, Compact = compact.Checked
            };
            root = null;
            fields.Enabled = false;
            try
            {
                await Task.Run(() => Run(request, text => Invoke(new Action(() => status.Text = text)), path => root = path));
            }
            catch (Exception error) { status.Text = "无法打开只读窗口。" + error.Message; }
            finally
            {
                fields.Enabled = true;
                folder.Enabled = root != null && Directory.Exists(root);
                report.Enabled = root != null && File.Exists(ReportPath(root));
            }
        }
    }
}
