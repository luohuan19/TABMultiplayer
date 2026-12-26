// Standalone net48 WinExe. Do not load the game or the Mod into the GUI process.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class JoinRoom
{
    const string Launcher = "They Are Billions Unofficial Multiplayer Mod.exe";
    const string Mod = "TABMP.Multiplayer.dll";
    const int MiB = 1024 * 1024;
    static readonly string[] Files = { "header.txt", "session.zxsav", "session.zxcheck", "start.bin", "grid.bin" };
    static readonly string Source = AppDomain.CurrentDomain.BaseDirectory;

    sealed class Seat
    {
        public int Slot, Players, Ticks, Port;
    }

    static string Number(int n) { return n.ToString(CultureInfo.InvariantCulture); }

    static int Integer(string text, int min, int max, string label)
    {
        int n;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out n) ||
            n < min || n > max || Number(n) != text)
            throw new InvalidDataException(label + "须为 " + min + " 到 " + max + " 之间的整数。");
        return n;
    }

    static Seat Parse(byte[] bytes)
    {
        foreach (byte b in bytes)
            if (b != 10 && (b < 33 || b > 126)) throw new InvalidDataException("席位文件含有非法字符。");
        string[] v = Encoding.ASCII.GetString(bytes).Split('\n');
        Guid token;
        if (v.Length != 7 || v[0] != "TABMP-SEAT-1" || v[6] != "" ||
            !Guid.TryParseExact(v[5], "D", out token) || token == Guid.Empty)
            throw new InvalidDataException("无法识别席位文件，请重新获取席位包。");
        int players = Integer(v[2], 1, 6, "玩家数");
        return new Seat {
            Slot = Integer(v[1], 1, players, "席位号"), Players = players,
            Ticks = Integer(v[3], 240, 100000, "模拟帧数"), Port = Integer(v[4], 1, 65535, "服务端端口")
        };
    }

    // Verify the actual expansion as well as the central directory. Never extract to an archive-supplied path.
    static void Copy(ZipArchiveEntry entry, Stream output)
    {
        using (var input = entry.Open())
        {
            byte[] buffer = new byte[65536];
            long remaining = entry.Length;
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (count > remaining) throw new InvalidDataException("席位包文件超出声明大小。");
                output.Write(buffer, 0, count);
                remaining -= count;
            }
            if (remaining != 0) throw new InvalidDataException("席位包文件不完整。");
        }
    }

    // A null destination only previews the ticket and tunnel command.
    static Seat ReadSeat(string zip, string destination)
    {
        using (var input = File.OpenRead(zip))
        {
            if (input.Length > 257L * MiB) throw new InvalidDataException("席位包过大。");
            using (var archive = new ZipArchive(input, ZipArchiveMode.Read))
            {
                var missing = new HashSet<string>(Files, StringComparer.Ordinal) { "seat.txt" };
                long total = 0;
                foreach (var entry in archive.Entries)
                {
                    int max = entry.FullName == "seat.txt" ? 128 : entry.FullName == "header.txt" ? MiB : 128 * MiB;
                    if (!missing.Remove(entry.FullName) || entry.Length <= 0 || entry.Length > max ||
                        (total += entry.Length) > 256L * MiB)
                        throw new InvalidDataException("席位包包含重复、多余或大小异常的文件。");
                }
                if (missing.Count != 0) throw new InvalidDataException("席位包缺少文件，请使用完整的 ZIP。");
                using (var ticket = new MemoryStream())
                {
                    Copy(archive.GetEntry("seat.txt"), ticket);
                    var seat = Parse(ticket.ToArray());
                    if (destination != null)
                    {
                        foreach (string name in Files)
                            using (var output = new FileStream(Path.Combine(destination, name), FileMode.CreateNew))
                                Copy(archive.GetEntry(name), output);
                        foreach (string name in new[] { "hashes.bin", "commands.bin" })
                            new FileStream(Path.Combine(destination, name), FileMode.CreateNew).Dispose();
                        using (var output = new FileStream(Path.Combine(destination, "seat.txt"), FileMode.CreateNew))
                            ticket.WriteTo(output);
                    }
                    return seat;
                }
            }
        }
    }

    static int LocalPort(string port, Seat seat)
    {
        return port.Length == 0 ? seat.Port : Integer(port, 1, 65535, "本机端口");
    }

    static string GameFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请选择游戏安装目录。");
        string game = Path.GetFullPath(path);
        string exe = Path.Combine(game, "TheyAreBillions.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("游戏目录中没有 TheyAreBillions.exe。");
        // Same supported GOG build as TABMP.ModInfo. Avoid launching an unattended error dialog.
        using (var md5 = MD5.Create())
        using (var input = File.OpenRead(exe))
            if (BitConverter.ToString(md5.ComputeHash(input)).Replace("-", "") != "9DE0E110979177FB693F9A99D4EFF8BD")
                throw new InvalidDataException("本实验只支持 64 位 GOG 1.1.4 版游戏。");
        return game.TrimEnd('\\', '/') + "\\.";
    }

    static int Run(string game, string zip, string port, bool headless, bool testOrders, bool compact, Action<string> report)
    {
        game = GameFolder(game);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) throw new IOException("找不到本地应用数据目录。");
        string root = Path.Combine(local, "TABMP", "probe", Guid.NewGuid().ToString("N"));
        if (Directory.Exists(root)) throw new IOException("无法创建独立的运行目录。");
        string mod = Directory.CreateDirectory(Path.Combine(root, "mod")).FullName;
        string start = Directory.CreateDirectory(Path.Combine(root, "start")).FullName;
        // The launcher reads configuration next to its own executable, regardless of WorkingDirectory.
        foreach (var name in new[] { Launcher, Mod, "0Harmony.dll", "Mono.Cecil.dll" })
            File.Copy(Path.Combine(Source, name), Path.Combine(mod, name), false);
        var assembly = Assembly.ReflectionOnlyLoad(File.ReadAllBytes(Path.Combine(mod, Mod)));
        if (assembly.GetType("TABMP.MP.SeatTicket") == null)
            throw new InvalidDataException("请使用独立实验包内的程序，不能与普通 Mod 混用。");
        try
        {
            Seat seat = ReadSeat(zip, start);
            var info = new ProcessStartInfo {
                FileName = Path.Combine(mod, Launcher), WorkingDirectory = mod, UseShellExecute = false,
                Arguments = "--auto --unattended --woven --game-dir \"" + game + "\" --window " +
                    (headless || compact ? "800x600" : "1280x720") + " --instance seat" + Number(seat.Slot) +
                    " --bot-seed " + Number(450 + seat.Slot) + " --replay \"" + start +
                    "\" --max-ticks " + Number(seat.Ticks) + " --ticks-per-frame 1 --no-draw-trace"
            };
            var inherited = new List<string>();
            foreach (string key in info.EnvironmentVariables.Keys)
                if (key.StartsWith("TABMP_", StringComparison.OrdinalIgnoreCase)) inherited.Add(key);
            foreach (string key in inherited) info.EnvironmentVariables.Remove(key);
            info.EnvironmentVariables["TABMP_ENGINE_PROBE"] = headless ? "headless-seat" : "desktop-authority";
            info.EnvironmentVariables["TABMP_SEAT_PORT"] = Number(LocalPort(port, seat));
            if (testOrders) info.EnvironmentVariables["TABMP_SEAT_ORDERS"] = "1";
            using (var child = Process.Start(info))
            {
                child.WaitForExit();
                if (child.ExitCode != 0) return child.ExitCode;
                string result = Path.Combine(start, "verified.txt");
                return File.Exists(result) && File.ReadAllText(result) == Number(seat.Ticks) ? 0 : 3;
            }
        }
        finally
        {
            report(root);
            File.Delete(Path.Combine(start, "seat.txt"));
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
        // Keep automated runs free of GUI initialisation, including under Wine without DISPLAY.
        try
        {
            const string usage = "JoinRoom.exe --game-dir <GOG> --seat <ZIP> [--port <1..65535>] [--compact] [--headless [--test-orders]]";
            var options = new Dictionary<string, string>();
            for (int i = 0; i < args.Length; i++)
            {
                string key = args[i];
                if (options.ContainsKey(key)) throw new ArgumentException(usage);
                if (key == "--headless" || key == "--test-orders" || key == "--compact") options.Add(key, "");
                else if ((key == "--game-dir" || key == "--seat" || key == "--port") &&
                         ++i < args.Length && args[i].Length > 0) options.Add(key, args[i]);
                else throw new ArgumentException(usage);
            }
            if (!options.ContainsKey("--game-dir") || !options.ContainsKey("--seat"))
                throw new ArgumentException(usage);
            if (options.ContainsKey("--test-orders") && !options.ContainsKey("--headless"))
                throw new ArgumentException(usage);
            return Run(options["--game-dir"], options["--seat"], options.ContainsKey("--port") ? options["--port"] : "",
                options.ContainsKey("--headless"), options.ContainsKey("--test-orders"), options.ContainsKey("--compact"),
                path => Console.Error.WriteLine("TABMP run " + path));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    sealed class Window : Form
    {
        readonly TextBox game = new TextBox(), zip = new TextBox { ReadOnly = true }, port = new TextBox();
        readonly CheckBox compact = new CheckBox { AutoSize = true, Text = "使用 800 × 600 小窗口（默认 1280 × 720）" };
        readonly TextBox tunnel = new TextBox { ReadOnly = true };
        readonly TextBox results = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Visible = false };
        readonly Label status = new Label { AutoSize = true };
        readonly Button join = new Button { Text = "加入测试", AutoSize = true, Enabled = false };
        readonly TableLayoutPanel fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoSize = true };
        Seat preview;

        internal Window()
        {
            Text = "TABMP 云端联机测试";
            Font = new Font("Microsoft YaHei UI", 10);
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            MaximizeBox = false;
            Padding = new Padding(16);
            Controls.Add(fields);
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 425));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Wide(new Label { Text = "请使用独立测试账户，关闭其他游戏实例，只打开房主发给你的席位包。", AutoSize = true });
            Row("游戏目录", game, "选择目录", PickGame);
            Row("席位包", zip, "选择 ZIP", PickSeat);
            Row("本机端口", port, null, null);
            Wide(new Label { Text = "端口留空时沿用席位包中的端口。如果需要 SSH 隧道，请在 PowerShell 执行下方命令，\r\n将 mc 换成你的 SSH 主机别名，并保持终端打开。程序不会自动连接 SSH。", AutoSize = true });
            tunnel.Dock = DockStyle.Fill;
            Wide(tunnel);
            Wide(compact);
            Wide(status);
            Wide(results);
            Wide(join);
            port.TextChanged += delegate { UpdateTunnel(); };
            join.Click += Join;
            FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (!fields.Enabled && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    MessageBox.Show(this, "请先退出游戏，程序会在游戏退出后清理临时席位文件。");
                }
            };
            UpdateTunnel();
        }

        void Wide(Control control)
        {
            control.Margin = new Padding(3, 7, 3, 7);
            fields.Controls.Add(control, 0, fields.RowCount++);
            fields.SetColumnSpan(control, 3);
        }

        void Row(string label, TextBox box, string action, EventHandler click)
        {
            int row = fields.RowCount++;
            fields.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            box.Dock = DockStyle.Fill;
            fields.Controls.Add(box, 1, row);
            if (action == null) return;
            var button = new Button { Text = action, AutoSize = true };
            button.Click += click;
            fields.Controls.Add(button, 2, row);
        }

        void PickGame(object sender, EventArgs e)
        {
            using (var dialog = new FolderBrowserDialog { Description = "选择包含 TheyAreBillions.exe 的目录", ShowNewFolderButton = false })
                if (dialog.ShowDialog(this) == DialogResult.OK) game.Text = dialog.SelectedPath;
        }

        void PickSeat(object sender, EventArgs e)
        {
            using (var dialog = new OpenFileDialog { Filter = "席位包 (*.zip)|*.zip", RestoreDirectory = true })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                preview = null;
                zip.Text = dialog.FileName;
                try { preview = ReadSeat(zip.Text, null); }
                catch (Exception error) { MessageBox.Show(this, error.Message, "无法读取席位包"); }
                UpdateTunnel();
            }
        }

        void UpdateTunnel()
        {
            join.Enabled = false;
            tunnel.Clear();
            status.Text = "请选择游戏目录和席位包。";
            if (preview == null) return;
            try
            {
                int local = LocalPort(port.Text.Trim(), preview);
                tunnel.Text = "ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:" + Number(local) +
                              ":127.0.0.1:" + Number(preview.Port) + " mc";
                status.Text = "席位 " + preview.Slot + " / " + preview.Players + "，共 " + preview.Ticks + " 帧。";
                join.Enabled = true;
            }
            catch (InvalidDataException error) { status.Text = error.Message; }
        }

        async void Join(object sender, EventArgs e)
        {
            string folder = game.Text.Trim().Trim('"'), archive = zip.Text, local = port.Text.Trim(), root = null;
            bool small = compact.Checked;
            fields.Enabled = false;
            results.Visible = false;
            status.Text = "等待游戏退出…";
            try
            {
                int result = await Task.Run(() => Run(folder, archive, local, false, false, small, path => root = path));
                status.Text = result == 0 ? "本机逐帧校验通过。下方为诊断目录。" :
                    "联机未完成，退出码 " + result + "。请查看下方目录中的 mod\\logs。";
            }
            catch (Exception error)
            {
                status.Text = "启动失败。";
                MessageBox.Show(this, error.Message, Text);
            }
            finally
            {
                fields.Enabled = true;
                results.Text = root;
                results.Visible = root != null;
            }
        }
    }
}
