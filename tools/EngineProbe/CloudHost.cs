using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Only the host needs SSH access. The payload is either a save pair and its
// slot name or a small list of map parameters. Local paths stay in this UI.
internal sealed class CloudHost : Form
{
    const int MiB = 1024 * 1024;
    const int MaxArchive = 258 * MiB;
    static readonly string[] Extensions = { ".zxsav", ".zxcheck" };
    readonly string game;
    readonly bool configured = RoomInvite.Configured;
    readonly int quick = Choice("QUICK", 0, 1, 2);
    readonly int delay = Choice("DELAY", 0, 3, 6, 9);
    readonly int threads = Choice("THREADS", 0, 2, 3, 4, 6, 8);
    readonly bool independent = Setting("MULTI") == "1";
    readonly bool hasSettings = Setting("MODE") == "new" || Setting("MODE") == "load";
    readonly RadioButton fresh = new RadioButton { Text = "按启动器设置新建生存地图", AutoSize = true };
    readonly RadioButton load = new RadioButton { Text = "读取存档", AutoSize = true };
    readonly Label summary = Caption("");
    readonly TextBox source = new TextBox { ReadOnly = true, Dock = DockStyle.Fill };
    readonly TextBox alias = new TextBox { MaxLength = 63, Width = 150 };
    readonly TextBox room = new TextBox { Dock = DockStyle.Fill };
    readonly NumericUpDown players = new NumericUpDown { Minimum = 1, Maximum = 6, Value = 1, Width = 65 };
    readonly CheckBox byNumber = new CheckBox { Text = "房间号邀请", AutoSize = true };
    readonly TextBox code = new TextBox { ReadOnly = true, Width = 100 };
    readonly Button copyInvite = new Button { Text = "复制邀请", AutoSize = true };
    readonly Label inviteHint = Caption("");
    readonly TextBox password = new TextBox { UseSystemPasswordChar = true, MaxLength = 256, Width = 195 };
    readonly CheckBox showPassword = new CheckBox { Text = "显示密码", AutoSize = true };
    readonly Button copyPassword = new Button { Text = "复制密码", AutoSize = true };
    readonly Button generate = new Button { Text = "随机生成", AutoSize = true };
    readonly CheckBox timed = new CheckBox { Text = "限时（帧）", AutoSize = true };
    readonly NumericUpDown ticks = new NumericUpDown { Maximum = 100000, Minimum = 240, Value = 9000, Increment = 900, Width = 105 };
    readonly Label duration = Caption("");
    readonly Label stateText = Caption("");
    readonly Button local = new Button { Text = "原版存档", AutoSize = true };
    readonly Button cloud = new Button { Text = "云端存档", AutoSize = true };
    readonly Button browse = new Button { Text = "浏览其他目录", AutoSize = true };
    readonly Button latest = new Button { Text = "选用本次下载", AutoSize = true };
    readonly Button folder = new Button { Text = "打开下载目录", AutoSize = true };
    readonly Button start = new Button { Text = "上传并开房", AutoSize = true };
    readonly Button join = new Button { Text = "加入房间", AutoSize = true };
    readonly Button export = new Button { Text = "导出队友席位包", AutoSize = true };
    readonly Button save = new Button { Text = "保存并拉回本地，继续游戏", AutoSize = true };
    readonly Button fetch = new Button { Text = "取回最近存档", AutoSize = true };
    readonly Button copy = new Button { Text = "复制存档 ID", AutoSize = true };
    readonly Button attach = new Button { Text = "接管已有房间", AutoSize = true };
    readonly Button pause = new Button { Text = "全员暂停", AutoSize = true };
    readonly Button finish = new Button { Text = "保存并结束房间", AutoSize = true };
    readonly Button cancel = new Button { Text = "取消开房", AutoSize = true };
    readonly TextBox log = new TextBox {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill
    };
    readonly CancellationTokenSource closing = new CancellationTokenSource();
    Task download = Task.CompletedTask;
    string downloaded;
    enum Phase { Idle, Starting, Lobby, Playing, Paused, Ending, Final, Closed, Cancelled }
    Phase phase;
    bool saving, exporting, controlling;
    bool preferNumber = true, attached, hostTaken, cancelling;
    // null for a host-supplied password, "" for a new automatic password,
    // otherwise the save ID it belongs to (for a transient SSH reconnect).
    string generatedFor;
    int commandVersion;
    int Limit => timed.Checked ? (int)ticks.Value : 0;
    bool Active => phase == Phase.Playing || phase == Phase.Paused;

    internal CloudHost(string gameDirectory, string server, string roomPassword = null)
    {
        game = (gameDirectory ?? "").Trim().Trim('"');
        password.Text = roomPassword ?? Setting("PASSWORD");
        alias.Text = string.IsNullOrWhiteSpace(server) ? "mc" : server.Trim();
        Text = "TABMP 云端开房";
        Font = new Font("Microsoft YaHei UI", 10);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Font;
        AutoScroll = true;
        ClientSize = new Size(760, 730);
        MinimumSize = new Size(620, 500);
        Padding = new Padding(16);
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 15, AutoScroll = true };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(fields);
        var modes = new FlowLayoutPanel { AutoSize = true };
        modes.Controls.AddRange(new Control[] { fresh, load });
        Wide(fields, 0, modes);
        Wide(fields, 1, summary);
        fields.Controls.Add(Caption("本地存档"), 0, 2);
        fields.Controls.Add(source, 1, 2);
        var sources = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        sources.Controls.AddRange(new Control[] { local, cloud, browse, latest, folder });
        Wide(fields, 3, sources);
        var settings = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        timed.CheckedChanged += delegate { RefreshButtons(); };
        ticks.ValueChanged += delegate { RefreshButtons(); };
        settings.Controls.AddRange(new Control[] { Caption("SSH 别名"), alias, Caption("人数"), players,
            timed, ticks, duration });
        Wide(fields, 4, settings);
        Wide(fields, 5, Caption("仅支持共享基地。暂不支持独立基地、自定 IP 和端口、UPnP 及局域网修复模式。"));
        Wide(fields, 6, Caption("输入延迟 " + (delay == 0 ? "自动" : delay + " 帧") +
            " · 云端模拟 " + (threads == 0 ? "自动，按服务器配额" : Math.Min(threads, 4) + " 线程") +
            "（最多 4 线程） · 所有队友都会收到开局副本。"));
        var invitation = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        invitation.Controls.AddRange(new Control[] { byNumber, code, copyInvite, inviteHint });
        Wide(fields, 7, invitation);
        var passwords = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        passwords.Controls.AddRange(new Control[] { Caption("房间密码"), password, showPassword, copyPassword, generate });
        Wide(fields, 8, passwords);
        fields.Controls.Add(Caption("存档 ID"), 0, 9);
        fields.Controls.Add(room, 1, 9);
        Wide(fields, 10, Caption("存档 ID 仅供房主接管房间或取回存档。请另行保管本局密码，重新接管时可能需要。"));
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        actions.Controls.AddRange(new Control[] { start, join, export, copy, attach });
        Wide(fields, 11, actions);
        var controls = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        controls.Controls.AddRange(new Control[] { pause, save, fetch, finish, cancel });
        Wide(fields, 12, controls);
        Wide(fields, 13, stateText);
        log.MinimumSize = new Size(0, 90);
        Wide(fields, 14, log);
        for (int i = 0; i < fields.RowCount - 1; ++i) fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string saveDir = Setting("SAVEDIR");
        local.Click += delegate { Pick(saveDir.Length > 0 ? saveDir : Path.Combine(documents, "My Games", "They Are Billions", "Saves")); };
        cloud.Click += delegate { Pick(Path.Combine(documents, "TABMP", "CloudSaves")); };
        browse.Click += delegate { Pick(null); };
        latest.Click += delegate { SelectSave(downloaded); };
        folder.Click += delegate {
            try
            {
                if (documents.Length == 0) throw new IOException("找不到文档目录。");
                string path = downloaded == null ? Path.Combine(documents, "TABMP", "CloudSaves") :
                    Path.GetDirectoryName(downloaded);
                if (!Directory.Exists(path)) throw new IOException("还没有本地下载的存档。");
                using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { }
            }
            catch (Exception ex) { Report("未打开下载目录。" + ex.Message); }
        };
        copy.Click += delegate {
            try { Clipboard.SetText(room.Text); Report("存档 ID 已复制。"); }
            catch (Exception) { room.SelectAll(); room.Focus(); Report("请按 Ctrl+C 复制存档 ID。"); }
        };
        int count = Choice("PLAYERS", 1, 2, 3, 4, 5, 6, 7, 8);
        players.Maximum = Math.Max(6, count);
        players.Value = count;
        source.Text = Setting("SAVE");
        fresh.Checked = hasSettings && Setting("MODE") == "new" && source.TextLength == 0;
        load.Checked = !fresh.Checked;
        fresh.CheckedChanged += delegate { RefreshButtons(); };
        players.ValueChanged += delegate { ConfigureInvitation(); };
        byNumber.Click += delegate { preferNumber = byNumber.Checked; ConfigureInvitation(); };
        password.TextChanged += delegate { generatedFor = null; RefreshButtons(); };
        showPassword.CheckedChanged += delegate { password.UseSystemPasswordChar = !showPassword.Checked; };
        copyPassword.Click += delegate { CopySecret(false); };
        copyInvite.Click += delegate { CopySecret(true); };
        generate.Click += delegate { GeneratePassword(); };
        ConfigureInvitation();
        start.Click += StartRoom;
        attach.Click += StartRoom;
        join.Click += Join;
        export.Click += ExportSeats;
        pause.Click += ControlRoom;
        finish.Click += ControlRoom;
        cancel.Click += ControlRoom;
        save.Click += delegate { if (!saving && Active) download = Retrieve(true); };
        fetch.Click += delegate { if (!saving) download = Retrieve(false); };
        room.TextChanged += delegate { RefreshButtons(); };
        RestoreId();
        FormClosing += OnClosing;
        RefreshButtons();
        if (count > 6) Report("主启动器选择了 " + count + " 人。云端支持 1 至 6 人，请调整人数后开房。");
        if (!hasSettings) Report("要新建地图，请先在主启动器设置生存地图，然后从“云端房间”进入。");
        Report("存档下载到“文档\\TABMP\\CloudSaves”的独立目录。下次可选择其中的 TABMP_Rec.zxsav 续玩。");
    }

    static string Setting(string key) => Environment.GetEnvironmentVariable("TABMP_CLOUD_" + key) ?? "";

    // Retain only the latest ID per SSH alias on this PC. Control still
    // requires SSH access and a matching live room on the remote machine.
    string IdPath()
    {
        string directory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (directory.Length == 0) throw new IOException("未找到应用数据目录。");
        return Path.Combine(directory, "TABMP", "CloudRooms", "last-" + RoomTunnel.Alias(alias.Text.Trim()) + ".txt");
    }

    static bool ValidId(string id) => Regex.IsMatch(id, @"\A[a-f0-9]{32}\z");

    void RestoreId()
    {
        try
        {
            string file = IdPath();
            if (File.Exists(file) && new FileInfo(file).Length == 32)
            {
                string id = File.ReadAllText(file);
                if (ValidId(id)) room.Text = id;
            }
        }
        catch (Exception) { Report("未能读取上次的存档 ID，请手动粘贴。"); }
    }

    void RememberId(string id)
    {
        try
        {
            string file = IdPath();
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, id, Encoding.ASCII);
        }
        catch (Exception) { Report("未能记住本局存档 ID，请手动复制留存。"); }
    }

    static int Choice(string key, params int[] choices)
    {
        return int.TryParse(Setting(key), NumberStyles.None, CultureInfo.InvariantCulture, out int value) &&
            Array.IndexOf(choices, value) >= 0 ? value : choices[0];
    }

    static byte[] NewMap()
    {
        string name = Setting("NAME").Trim();
        if (name.Length == 0) name = "TABMP co-op";
        if (name.Length > 16 || Array.Exists(name.ToCharArray(), c => !char.IsLetterOrDigit(c) && c != ' ' && c != '-'))
            throw new ArgumentException("地图名称限 16 个字母、汉字、数字、空格或短横线，请在主启动器修改。");
        string seed = Setting("SEED").Trim();
        if (seed.Length != 0)
        {
            if (!int.TryParse(seed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n))
                throw new ArgumentException("请在主启动器输入有效的 32 位整数种子，或选择随机种子。");
            seed = n.ToString(CultureInfo.InvariantCulture);
        }
        string Field(string key, int min, int max)
        {
            if (!int.TryParse(Setting(key.ToUpperInvariant()), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
                value < min || value > max)
                throw new ArgumentException("地图参数 " + key + " 无效，请回到主启动器重新设置。");
            return key + "=" + value.ToString(CultureInfo.InvariantCulture);
        }
        string[] lines = { "name=" + name, Field("theme", 1, 6), "seed=" + seed, Field("duration", 0, 3),
            Field("population", 0, 5), Field("scale", 4, 8), Field("spread", 0, 2), Field("types", 0, 1),
            Field("extras", 0, 1), Field("quick", 0, 2) };
        return new UTF8Encoding(false, true).GetBytes(string.Join("\n", lines) + "\n");
    }

    void SelectSave(string path)
    {
        source.Text = path;
        load.Checked = true;
        RefreshButtons();
    }

    static Label Caption(string text)
    {
        return new Label { Text = text, AutoSize = true, MaximumSize = new Size(650, 0), Anchor = AnchorStyles.Left };
    }

    static void Wide(TableLayoutPanel fields, int row, Control control)
    {
        control.Margin = new Padding(3, 5, 3, 5);
        fields.Controls.Add(control, 0, row);
        fields.SetColumnSpan(control, fields.ColumnCount);
    }

    void Report(string text)
    {
        if (closing.IsCancellationRequested) return;
        if (log.TextLength > 24000) log.Clear();
        log.AppendText(text + Environment.NewLine);
    }

    void GeneratePassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var random = new byte[12];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
        password.Text = new string(Array.ConvertAll(random, b => alphabet[b & 31]));
        generatedFor = "";
    }

    void ConfigureInvitation()
    {
        if (phase != Phase.Idle) return;
        byNumber.Checked = configured && preferNumber && players.Value > 1;
        if (byNumber.Checked && password.TextLength == 0) GeneratePassword();
        if (!byNumber.Checked && generatedFor != null) password.Clear();
        RefreshButtons();
    }

    void CopySecret(bool includeCode)
    {
        if (password.TextLength == 0 || (includeCode && !copyInvite.Enabled)) return;
        try
        {
            string prefix = includeCode ? "房间号 " + code.Text + Environment.NewLine + "密码 " : "";
            Clipboard.SetText(prefix + password.Text);
            Report((includeCode ? "房间号和密码" : "密码") + "已复制，请只私发给队友。");
        }
        catch (Exception) { Report("无法写入剪贴板，请稍后再试。"); }
    }

    void RefreshButtons()
    {
        if (closing.IsCancellationRequested) return;
        bool idle = phase == Phase.Idle && !saving && !exporting && !controlling;
        bool available = !saving && !controlling && !exporting;
        bool hasId = ValidId(room.Text);
        bool numbered = byNumber.Checked;
        bool hasPassword = password.TextLength != 0;
        byNumber.Enabled = idle && configured && players.Value > 1;
        password.ReadOnly = !idle && !(attached && phase == Phase.Lobby);
        generate.Enabled = idle && numbered;
        copyPassword.Enabled = hasPassword;
        code.Enabled = numbered;
        copyInvite.Enabled = numbered && phase == Phase.Lobby && !controlling && code.TextLength == 8 && hasPassword;
        inviteHint.Text = players.Value == 1 ? "单人房无需邀请，密码可选。" :
            !numbered ? (configured ? "使用席位 ZIP，密码可选。" : "未配置房间号服务，使用席位 ZIP。") :
            phase == Phase.Lobby ? (attached ? "请确认原密码，再复制邀请。" : "将邀请私发给队友即可。") :
            phase != Phase.Idle ? "仅在等待入场时可邀请。" :
            hasPassword ? "开房后可复制房间号和密码。" : "请输入密码或随机生成。";
        alias.ReadOnly = room.ReadOnly = !idle;
        fresh.Enabled = idle && hasSettings;
        load.Enabled = idle;
        source.Enabled = !fresh.Checked;
        string quickText = new[] { "", " · 快速开局（解锁科技）", " · 快速开局（不解锁科技）" }[quick];
        summary.Text = !fresh.Checked ? "仅读取共享基地存档和同名校验文件，沿用原地图。" + quickText :
            independent ? "主启动器已选择独立基地。请改为共享基地后重新打开云端房间，或选择共享基地存档。" :
            Setting("NAME") + " · " + Setting("MAP_TEXT") + " · 地图 ×" +
            (Choice("SCALE", 4, 5, 6, 7, 8) / 4.0).ToString("0.##", CultureInfo.InvariantCulture) +
            " · " + (Setting("SEED").Length == 0 ? "随机种子" : "种子 " + Setting("SEED")) +
            quickText +
            "\r\n全新云端容器通常只解锁了“幽深森林”。其他地图可能无法开房。";
        local.Enabled = cloud.Enabled = browse.Enabled = players.Enabled = timed.Enabled = idle;
        ticks.Enabled = timed.Checked && idle;
        int seconds = Limit / 30;
        duration.Text = timed.Checked ? $"约 {seconds / 60} 分 {seconds % 60:D2} 秒" : "不限时";
        stateText.Text = phase switch {
            Phase.Starting => "正在连接服务器…",
            Phase.Lobby when hostTaken => "房主已入场，正在等待队友。如果游戏已关闭，请等 1 号席位释放后重新加入。",
            Phase.Lobby => "正在等待全员入场。房主可加入 1 号席位，也可取消开房。",
            Phase.Playing => "对局进行中",
            Phase.Paused => "全员已暂停，可以保存进度。",
            Phase.Ending when cancelling => "正在取消开房，请等待服务器关闭房间…",
            Phase.Ending => "正在等待云端关闭房间…",
            Phase.Cancelled => "已取消开房，原存档保留。可重新开房。",
            Phase.Final or Phase.Closed => "房间已结束。",
            _ => "请新建房间，或填写存档 ID 接管已有房间。"
        };
        latest.Enabled = idle && downloaded != null;
        start.Text = fresh.Checked ? "新建并开房" : "上传并开房";
        start.Enabled = idle && players.Value <= 6 && (!numbered || hasPassword) &&
            (fresh.Checked ? hasSettings && !independent : source.TextLength > 0);
        copy.Enabled = hasId;
        attach.Enabled = idle && hasId;
        join.Enabled = phase == Phase.Lobby && !hostTaken && !controlling && (!numbered || hasPassword);
        export.Visible = !numbered;
        export.Enabled = !numbered && phase == Phase.Lobby && available && players.Value > 1;
        finish.Visible = phase != Phase.Lobby;
        cancel.Visible = phase == Phase.Lobby;
        cancel.Enabled = phase == Phase.Lobby && available;
        pause.Text = phase == Phase.Paused ? "全员继续" : "全员暂停";
        pause.Enabled = finish.Enabled = save.Enabled = Active && available;
        save.Text = phase == Phase.Paused ? "保存并拉回本地，保持暂停" : "保存并拉回本地，继续游戏";
        fetch.Enabled = hasId && available && (idle || Active);
    }

    void OnClosing(object sender, FormClosingEventArgs e)
    {
        string warning = phase == Phase.Lobby
            ? "关闭管理窗口后，房间仍会等待玩家。要停止等待，请先点“取消开房”。仍要关闭此窗口吗？"
            : "关闭会中断传输和自动下载。要正常结束对局，请用“保存并结束房间”。仍要关闭此窗口吗？";
        if ((phase != Phase.Idle || saving || exporting || controlling) && e.CloseReason == CloseReason.UserClosing &&
            MessageBox.Show(this, warning, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        closing.Cancel();
    }

    void Pick(string folder)
    {
        if (folder != null && !Directory.Exists(folder))
        {
            Report("尚未找到 " + folder + "。如已保存到其他位置，请选择“浏览其他目录”。");
            return;
        }
        using (var picker = new OpenFileDialog {
            Title = "选择本地存档，需保留同名 .zxcheck 文件", Filter = "游戏存档 (*.zxsav)|*.zxsav",
            InitialDirectory = folder ?? "", RestoreDirectory = true
        })
        {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            SelectSave(picker.FileName);
        }
    }

    void Join(object sender, EventArgs e)
    {
        if (!join.Enabled) return;
        try
        {
            var info = new ProcessStartInfo { FileName = Application.ExecutablePath, UseShellExecute = false };
            if (game.Length > 0)
            {
                string path = Path.GetFullPath(game);
                if (path.Contains("\"")) throw new ArgumentException("游戏目录无效。");
                // A trailing backslash must not escape the closing quote.
                info.Arguments = "--game-dir \"" + path + (path.EndsWith("\\") ? "\\" : "") + "\"";
            }
            info.EnvironmentVariables["TABMP_CLOUD_HOST_ALIAS"] = RoomTunnel.Alias(alias.Text.Trim());
            info.EnvironmentVariables["TABMP_CLOUD_PASSWORD"] = password.Text;
            using (Process.Start(info)) { }
        }
        catch (Exception error) { Report("打开加入窗口失败。" + error.Message); }
    }

    async void ExportSeats(object sender, EventArgs e)
    {
        if (phase != Phase.Lobby || byNumber.Checked || exporting || players.Value < 2) return;
        string id = room.Text;
        using (var picker = new FolderBrowserDialog {
            Description = "选择本机私人目录。将新建本局子目录，请将各自的席位 ZIP 单独发给对应队友。",
            ShowNewFolderButton = true
        })
        {
            if (picker.ShowDialog(this) != DialogResult.OK || phase != Phase.Lobby || room.Text != id) return;
            try
            {
                exporting = true;
                RefreshButtons();
                string host = RoomTunnel.Alias(alias.Text.Trim()), directory = picker.SelectedPath;
                int count = (int)players.Value, limit = Limit;
                Report($"正在核对本局并下载第 2 至 {count} 号席位包…");
                string folder = await Task.Run(() => DownloadSeats(host, id, count, limit, directory));
                Report("席位包已导出到 " + folder + "。每人只发对应的一个 ZIP，请勿公开分享。");
            }
            catch (Exception error) { Report("未导出席位包。" + error.Message); }
            finally { exporting = false; RefreshButtons(); }
        }
    }

    string DownloadSeats(string host, string id, int count, int limit, string directory)
    {
        // 'current' can be reassigned to a later room with identical settings.
        // Verify its one-use ID on both sides of the batch before publishing.
        Remote(host, "verify", id, null);
        var temporary = new IDisposable[count + 1];
        var paths = new string[count + 1];
        try
        {
            for (int slot = 2; slot <= count; ++slot)
            {
                closing.Token.ThrowIfCancellationRequested();
                temporary[slot] = SeatDownload.Fetch(host, slot, out paths[slot]);
                JoinRoom.CheckInvitedSeat(paths[slot], slot, count, limit);
            }
            Remote(host, "verify", id, null);
            string suffix = Guid.NewGuid().ToString("N");
            string staging = Path.Combine(directory, ".partial-" + suffix);
            string folder = Path.Combine(directory, "TABMP-席位-" +
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + suffix.Substring(0, 8));
            Directory.CreateDirectory(staging);
            try
            {
                for (int slot = 2; slot <= count; ++slot)
                    File.Copy(paths[slot], Path.Combine(staging, "seat-" + slot + ".zip"), false);
                closing.Token.ThrowIfCancellationRequested();
                Directory.Move(staging, folder);
                return folder;
            }
            catch
            {
                for (int slot = 2; slot <= count; ++slot) File.Delete(Path.Combine(staging, "seat-" + slot + ".zip"));
                Directory.Delete(staging);
                throw;
            }
        }
        finally { foreach (var item in temporary) item?.Dispose(); }
    }

    // Only these explicit responses from the SSH helper can change controls.
    // Never display arbitrary SSH output or interpret a server-supplied path.
    sealed class Reply
    {
        internal Phase State;
        internal int Count, Ticks;
        internal string Code;
        internal bool FinishFailed, HostTaken;

        internal void Read(string line)
        {
            switch (line)
            {
                case "TABMP_LOBBY": State = Phase.Lobby; return;
                case "TABMP_RUNNING": State = Phase.Playing; return;
                case "TABMP_PAUSED": State = Phase.Paused; return;
                case "TABMP_ENDING": State = Phase.Ending; return;
                case "TABMP_FINAL": State = Phase.Final; return;
                case "TABMP_CANCELLED": State = Phase.Cancelled; return;
                case "TABMP_CLOSED": if (State != Phase.Cancelled) State = Phase.Closed; return;
                case "TABMP_HOST_TAKEN": HostTaken = true; return;
                case "TABMP_FINISH_FAILED": FinishFailed = true; return;
            }
            var invitation = Regex.Match(line, @"\ATABMP_CODE ([1-9][0-9]{7})\z");
            if (invitation.Success) { Code = invitation.Groups[1].Value; return; }
            var options = Regex.Match(line, @"\ATABMP_OPTIONS ([1-6]) (0|[1-9][0-9]{2,5})\z");
            if (options.Success && int.TryParse(options.Groups[2].Value, out int n) && TABMP.MP.RoomProbe.ValidLimit(n))
            {
                Count = options.Groups[1].Value[0] - '0';
                Ticks = n;
            }
        }
    }

    void ChangePhase(Phase next)
    {
        if (closing.IsCancellationRequested || phase == next) return;
        if (phase == Phase.Ending && !cancelling && (next == Phase.Playing || next == Phase.Paused))
            Report("最后一帧未保存，房间仍在运行。请检查进度后重试。");
        bool ended = phase == Phase.Final || phase == Phase.Closed || phase == Phase.Cancelled;
        phase = next;
        if (next == Phase.Idle)
        {
            attached = hostTaken = cancelling = false;
            code.Clear();
            showPassword.Checked = false;
            if (ended && generatedFor != null) password.Clear();
            ConfigureInvitation();
            return;
        }
        RefreshButtons();
        if (next == Phase.Lobby)
        {
            if (attached) Report("接管不会取回密码。如有密码，请在上方填写或核对开房时的原密码。");
            Report((hostTaken ? stateText.Text : "房间已就绪。点击“加入房间”使用房主席位 1。") + (players.Value == 1 ? "" :
                byNumber.Checked ? "点击“复制邀请”，队友凭房间号和密码加入。" : "请将其余席位包分别发给队友。"));
        }
        if (next == Phase.Playing || next == Phase.Paused || next == Phase.Ending)
            Report(stateText.Text);
    }

    async void ControlRoom(object sender, EventArgs e)
    {
        bool cancelLobby = sender == cancel;
        bool CanControl() => (cancelLobby ? phase == Phase.Lobby : Active) && !saving && !controlling && !exporting;
        if (!CanControl()) return;
        string id = room.Text;
        string action = cancelLobby ? "cancel" : sender == finish ? "finish" : phase == Phase.Paused ? "resume" : "pause";
        if (cancelLobby && MessageBox.Show(this,
            "取消后所有等待中的玩家都会断开，本局邀请失效。游戏尚未开始，没有对局进度需要保存，原存档会保留。确定取消开房吗？",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        if (action == "finish" && MessageBox.Show(this,
            "保存成功后将结束所有玩家的对局并下载最终存档。确定继续吗？", Text,
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        // The status monitor continues while a confirmation dialog is visible.
        // A lobby cancellation must never turn into an in-game finish.
        if (!CanControl() || room.Text != id)
        {
            if (cancelLobby) Report("房间状态已变化，未发送取消请求。请查看当前状态。");
            return;
        }
        try
        {
            controlling = true;
            commandVersion++;
            RefreshButtons();
            string host = RoomTunnel.Alias(alias.Text.Trim());
            Report(cancelLobby ? "正在请求取消开房…" : action == "finish" ? "正在请求保存并结束房间…" :
                action == "pause" ? "正在请求全员暂停…" : "正在请求全员继续…");
            Reply reply = await Task.Run(() => Remote(host, action, id, null));
            Phase expected = cancelLobby || action == "finish" ? Phase.Ending : action == "pause" ? Phase.Paused : Phase.Playing;
            if (reply.State != expected) throw new IOException("未收到服务器确认。");
            if (room.Text == id && (cancelLobby ? phase == Phase.Lobby : Active))
            {
                cancelling = cancelLobby;
                ChangePhase(expected);
            }
        }
        catch (Exception error)
        {
            Report((cancelLobby ? "未确认取消开房，将自动刷新房间状态。" : "房间控制未确认。") + error.Message);
        }
        finally { controlling = false; RefreshButtons(); }
    }

    async Task<Phase> MonitorRoom(string host, string id, Task<Reply> launch)
    {
        int failures = 0;
        while (!closing.IsCancellationRequested)
        {
            // The long-running session notifies us immediately on clean
            // shutdown. A lost SSH connection does not end the remote game.
            if (launch != null && launch.IsCompleted)
            {
                try
                {
                    Phase last = (await launch).State;
                    return last == Phase.Final || last == Phase.Cancelled ? last : Phase.Closed;
                }
                catch (Exception error)
                {
                    Report("开房连接已断开，正在重新查询本局。" + error.Message);
                    launch = null;
                }
            }
            if (!controlling)
            {
                int version = commandVersion;
                try
                {
                    Reply reply = await Task.Run(() => Remote(host, "status", id, null));
                    if (closing.IsCancellationRequested) break;
                    // A delayed status reply must not undo a more recent
                    // manual pause, resume or finish acknowledgement.
                    if (!controlling && version == commandVersion)
                    {
                        if (reply.State == Phase.Final || reply.State == Phase.Closed || reply.State == Phase.Cancelled)
                            return reply.State;
                        // During clean-up the seats have already been
                        // removed, so ENDING can arrive without options.
                        if (reply.State == Phase.Idle || (reply.State != Phase.Ending && reply.Count == 0))
                            throw new IOException("云端返回的房间状态不完整。");
                        if (failures != 0) Report("已恢复房间状态查询。");
                        failures = 0;
                        if (phase == Phase.Starting)
                        {
                            attached = true;
                            byNumber.Checked = reply.Code != null;
                            code.Text = reply.Code ?? "";
                            // A fresh window may already have generated the
                            // next room's password. Never offer it on attach.
                            if (generatedFor != null && generatedFor != id) password.Clear();
                            if (reply.Count > 0)
                            {
                                players.Value = reply.Count;
                                timed.Checked = reply.Ticks != 0;
                                if (timed.Checked) ticks.Value = reply.Ticks;
                            }
                            RememberId(id);
                            Report("已接管本局的房主控制。");
                            if (reply.FinishFailed) Report("上一次结束房间未能保存。");
                        }
                        if (reply.State == Phase.Lobby && hostTaken != reply.HostTaken)
                        {
                            hostTaken = reply.HostTaken;
                            if (phase == Phase.Lobby)
                            {
                                RefreshButtons();
                                Report(hostTaken ? stateText.Text : "1 号席位已释放。点击“加入房间”即可重新入场。");
                            }
                        }
                        ChangePhase(reply.State);
                    }
                }
                catch (Exception error)
                {
                    if (phase == Phase.Starting || ++failures >= 3) throw;
                    if (failures == 1) Report("暂时无法查询房间状态，将自动重试。" + error.Message);
                }
            }
            var delay = Task.Delay(phase == Phase.Ending ? 1500 : phase == Phase.Lobby ? 4000 : 9000, closing.Token);
            if (launch != null) await Task.WhenAny(launch, delay);
            else await delay;
        }
        throw new OperationCanceledException();
    }

    async void StartRoom(object sender, EventArgs e)
    {
        if (phase != Phase.Idle || saving || exporting || controlling) return;
        bool restoring = sender == attach;
        string id = restoring ? room.Text : Guid.NewGuid().ToString("N");
        byte[] pass = null;
        using var monitor = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        Task<Reply> launch = null;
        try
        {
            string host = RoomTunnel.Alias(alias.Text.Trim());
            if (restoring)
            {
                ChangePhase(Phase.Starting);
                Report("正在查询此存档 ID 对应的房间…");
            }
            else
            {
                bool numbered = byNumber.Checked;
                pass = TABMP.MP.RoomPassword.Encode(password.Text);
                if (numbered && (!configured || players.Value < 2 || pass.Length == 0))
                    throw new ArgumentException("房间号邀请需要配置云服务器、至少两人和房间密码。");
                string path = source.Text;
                if (fresh.Checked && (!hasSettings || independent)) throw new ArgumentException("请在主启动器选择共享基地。");
                byte[] map = fresh.Checked ? NewMap() : null;
                if (map == null && quick != 0 && MessageBox.Show(this,
                    "已启用快速开局，读取存档时也会应用加速和资源奖励。是否按此设置继续？",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
                int count = (int)players.Value, limit = Limit;
                ChangePhase(Phase.Starting);
                room.Text = id;
                Report((map == null ? "正在校验并上传本地存档。" : "正在提交新地图设置。") + "存档 ID 为 " + id);
                await Task.Run(() => {
                    if (map != null)
                    {
                        using (var settings = new MemoryStream(map, false)) Remote(host, "new", id, settings);
                        return;
                    }
                    using (var zip = Temporary())
                    {
                        Pack(zip, path);
                        Remote(host, "upload", id, zip);
                    }
                });
                closing.Token.ThrowIfCancellationRequested();
                RememberId(id);
                Report(map == null ? "上传完成，正在云端载入存档。请保持窗口打开。" : "云端正在生成生存地图。请保持窗口打开。");
                if (generatedFor != null) generatedFor = id;
                var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                launch = Task.Run(() => Remote(host, "start", id, null, ready, count, limit, pass, monitor.Token, numbered));
                await Task.WhenAny(ready.Task, launch);
                if (!ready.Task.IsCompleted)
                {
                    await launch; // Keep preparation errors, e.g. locked map.
                    throw new IOException("未收到房间就绪通知。");
                }
                string assigned = await ready.Task;
                if (numbered != (assigned != null))
                    throw new IOException("服务器未确认所选邀请方式，请用存档 ID 接管并检查房间状态。");
                code.Text = assigned ?? "";
                ChangePhase(Phase.Lobby);
            }
            Phase last = await MonitorRoom(host, id, launch);
            ChangePhase(last);
            await download;
            if (last == Phase.Final)
            {
                Report("房间已结束，云端已保存最后一帧。");
                await Retrieve(false);
            }
            else if (last == Phase.Cancelled) Report(stateText.Text);
            else Report("房间已关闭，未确认末帧保存。可尝试取回上次成功保存的进度。");
        }
        catch (Exception error)
        {
            Report((restoring || phase != Phase.Starting && phase != Phase.Idle
                ? "房间管理连接中断，请使用原 ID 重新接管或取回存档。"
                : "开房未完成。如已提交，可用本次 ID 接管。") + error.Message);
        }
        finally
        {
            // If status wins the race with start's terminal marker, release
            // only the local SSH monitor. The server owns the room lifecycle.
            monitor.Cancel();
            if (launch != null)
            {
                try { await launch; }
                catch (Exception) { } // Startup and live errors handled above.
            }
            if (pass != null) Array.Clear(pass, 0, pass.Length);
            ChangePhase(Phase.Idle);
        }
    }

    async Task Retrieve(bool live)
    {
        try
        {
            string host = RoomTunnel.Alias(alias.Text.Trim());
            string id = room.Text;
            saving = true;
            RefreshButtons();
            Report(live ? "正在请求云端保存新进度，当前运行或暂停状态将保留。" : "正在下载云端最近一次保存的进度…");
            string folder = await Task.Run(() => {
                using (var zip = Temporary())
                {
                    Remote(host, live ? "save" : "fetch", id, zip);
                    return Unpack(zip, id);
                }
            });
            downloaded = Path.Combine(folder, "TABMP_Rec.zxsav");
            Report("已下载到 " + folder);
        }
        catch (Exception error)
        {
            if (!live) Report("未取回存档。" + error.Message + " 请保留本局存档 ID。");
            else Report("保存或下载未完成。可点“取回最近存档”下载云端已保存的版本，无需重新开房。" + error.Message);
        }
        finally { saving = false; RefreshButtons(); }
    }

    static FileStream Temporary()
    {
        return new FileStream(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
    }

    static void ValidatePair(long save, long check, int slotBytes = 0)
    {
        if (save <= 0 || check <= 0 || save > 128 * MiB || check > 128 * MiB || save + check + slotBytes > 256 * MiB - 288)
            throw new InvalidDataException("存档或校验文件为空或过大。");
    }

    static void Pack(Stream stream, string path)
    {
        string slot = Path.GetFileNameWithoutExtension(path);
        byte[] name = new UTF8Encoding(false, true).GetBytes(slot);
        if (!string.Equals(Path.GetExtension(path), Extensions[0], StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(slot) || slot != slot.Trim() || slot.EndsWith(".") ||
            name.Length > 255 - Extensions[1].Length ||
            slot.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("请选择有效的 .zxsav 存档。");
        string checkPath = Path.ChangeExtension(path, Extensions[1]);
        if (!File.Exists(checkPath)) throw new FileNotFoundException("存档旁缺少同名 .zxcheck 校验文件。");
        using (var save = File.OpenRead(path))
        using (var check = File.OpenRead(checkPath))
        {
            ValidatePair(save.Length, check.Length, name.Length);
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            {
                using (var output = zip.CreateEntry("slot.txt").Open())
                    output.Write(name, 0, name.Length);
                using (var output = zip.CreateEntry("session.zxsav", CompressionLevel.Fastest).Open()) save.CopyTo(output);
                using (var output = zip.CreateEntry("session.zxcheck", CompressionLevel.Fastest).Open()) check.CopyTo(output);
            }
        }
        if (stream.Length > MaxArchive) throw new InvalidDataException("压缩后的存档过大。");
        stream.Position = 0;
    }

    static void CopyBounded(Stream input, Stream output, long remaining, bool exact)
    {
        byte[] buffer = new byte[65536];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (count > remaining) throw new InvalidDataException("下载内容超过大小限制。");
            output.Write(buffer, 0, count);
            remaining -= count;
        }
        if (exact && remaining != 0) throw new InvalidDataException("下载内容不完整。");
    }

    static string Unpack(Stream stream, string id)
    {
        // The service writes an ordinary two-entry ZIP, with no comment or
        // Zip64 extension. Bound its directory before ZipArchive allocates it.
        if (stream.Length < 42 || stream.Length > MaxArchive) throw new InvalidDataException("下载包大小异常。");
        stream.Position = stream.Length - 42;
        using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
        {
            if (reader.ReadUInt32() == 0x07064b50) throw new InvalidDataException("下载包格式异常。");
            stream.Position = stream.Length - 22;
            if (reader.ReadUInt32() != 0x06054b50 || reader.ReadUInt32() != 0 ||
                reader.ReadUInt16() != 2 || reader.ReadUInt16() != 2)
                throw new InvalidDataException("需要包含两个文件的完整存档包。");
            long size = reader.ReadUInt32();
            if (size > 4096 || size + reader.ReadUInt32() != stream.Length - 22 || reader.ReadUInt16() != 0)
                throw new InvalidDataException("存档包目录异常。");
        }
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(documents)) throw new IOException("无法找到文档目录。");
        string root = Directory.CreateDirectory(Path.Combine(documents, "TABMP", "CloudSaves")).FullName;
        string pending = Path.Combine(root, ".partial-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            + "-" + id + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        stream.Position = 0;
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, true))
        {
            var save = zip.GetEntry("TABMP_Rec.zxsav");
            var check = zip.GetEntry("TABMP_Rec.zxcheck");
            if (zip.Entries.Count != 2 || save == null || check == null)
                throw new InvalidDataException("下载包须包含一对完整的 TABMP_Rec 存档。");
            ValidatePair(save.Length, check.Length);
            Directory.CreateDirectory(pending);
            try
            {
                foreach (string extension in Extensions)
                {
                    string name = "TABMP_Rec" + extension;
                    var entry = zip.GetEntry(name);
                    using (var input = entry.Open())
                    using (var output = new FileStream(Path.Combine(pending, name), FileMode.CreateNew))
                        CopyBounded(input, output, entry.Length, true);
                }
                Directory.Move(pending, folder);
            }
            catch
            {
                foreach (string extension in Extensions) File.Delete(Path.Combine(pending, "TABMP_Rec" + extension));
                Directory.Delete(pending);
                throw;
            }
        }
        return folder;
    }

    Reply Remote(string host, string action, string id, Stream zip, TaskCompletionSource<string> ready = null,
                 int count = 0, int limit = 0, byte[] pass = null, CancellationToken stop = default, bool numbered = false)
    {
        if (!ValidId(id)) throw new ArgumentException("存档 ID 须为 32 位小写十六进制字符。");
        string command = "bash tabmp-check/tools/cloud-host-v394.sh " + action + " " + id;
        if (action == "start")
        {
            command += string.Format(CultureInfo.InvariantCulture, " {0} {1} {2} {3}", count, limit, delay, threads);
            command += (pass != null && pass.Length > 0 ? " 1 " : " 0 ") + quick.ToString(CultureInfo.InvariantCulture);
            if (numbered) command += " 1";
        }
        var info = new ProcessStartInfo {
            FileName = RoomTunnel.OpenSsh("ssh.exe"),
            Arguments = RoomTunnel.Options + " -T -o ClearAllForwardings=yes " + RoomTunnel.Alias(host) + " " + command,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        // Even an SSH profile configured with SendEnv must not forward GUI
        // settings such as the local save directory to the server.
        RoomTunnel.CleanEnvironment(info);
        closing.Token.ThrowIfCancellationRequested();
        using (var child = Process.Start(info))
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(closing.Token, stop))
        using (timeout.Token.Register(() => Stop(child)))
        {
            // Play time excludes pauses and ballots. Only bound preparation,
            // then rely on the SSH keepalive and explicit local cancellation.
            timeout.CancelAfter(action == "start" ? 1200000 : action == "status" ? 30000 : 900000);
            var reply = new Reply();
            var errors = new StringBuilder();
            child.ErrorDataReceived += (sender, e) => {
                if (e.Data != null && errors.Length < 8192) errors.AppendLine(e.Data);
            };
            try
            {
                child.BeginErrorReadLine();
                if (action != "save" && action != "fetch")
                {
                    child.OutputDataReceived += (sender, e) => {
                        if (e.Data == null) return;
                        if (e.Data == "TABMP_READY" && ready != null)
                        {
                            timeout.CancelAfter(Timeout.Infinite);
                            ready.TrySetResult(reply.Code);
                        }
                        else reply.Read(e.Data);
                    };
                    child.BeginOutputReadLine();
                }
                try
                {
                    using (var input = child.StandardInput.BaseStream)
                    {
                        if (action == "upload" || action == "new") zip.CopyTo(input);
                        if (action == "start" && pass != null && pass.Length > 0)
                        {
                            input.Write(pass, 0, pass.Length);
                            Array.Clear(pass, 0, pass.Length);
                        }
                    }
                }
                catch (IOException) when (child.WaitForExit(3000) && child.ExitCode != 0)
                {
                    // An SSH setup failure can close stdin during a large
                    // upload. Show the host-key/authentication error below.
                }
                if (action == "save" || action == "fetch")
                    CopyBounded(child.StandardOutput.BaseStream, zip, MaxArchive, false);
                child.WaitForExit();
                if (child.ExitCode == 127)
                    throw new IOException("请确认服务器已安装开房脚本 tabmp-check/tools/cloud-host-v394.sh。");
                if (child.ExitCode == 255) throw new IOException(RoomTunnel.Error(errors.ToString()));
                if (child.ExitCode != 0)
                {
                    // cloud-host.sh emits a short Chinese message. Keep SSH
                    // diagnostics, paths and Python tracebacks out of the UI.
                    var reason = Regex.Match(errors.ToString(), @"(?m)^([\u4e00-\u9fff，。 ID]{2,96}。)\r?$");
                    throw new IOException(reason.Success ? reason.Groups[1].Value :
                        "云服务器未完成请求，请检查房间状态和存档是否可用。");
                }
                return reply;
            }
            finally
            {
                Stop(child);
                if (timeout.IsCancellationRequested) throw new TimeoutException("云端请求超时或已取消。");
            }
        }
    }

    static void Stop(Process child)
    {
        try { if (!child.HasExited) child.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
