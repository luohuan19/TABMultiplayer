using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Only the host needs SSH access. The payload is either a save pair and its
// slot name or a small list of map parameters. Local paths stay in this UI.
internal sealed class CloudHost : UserControl
{
    const int MiB = 1024 * 1024;
    const int MaxArchive = 258 * MiB;
    static readonly string[] Extensions = { ".zxsav", ".zxcheck" };
    readonly JoinRoom.Window guest;
    readonly Func<string, string> read;
    readonly bool configured = RoomInvite.Configured;
    int quick, delay, threads;
    bool independent, hasSettings;
    internal Action Changed;
    internal bool InUse => phase != Phase.Idle || saving || exporting || controlling;
    internal void RefreshActions() => RefreshButtons();
    readonly FlowLayoutPanel modes = new FlowLayoutPanel { AutoSize = true };
    readonly Label sourceLabel = Caption("本地存档");
    readonly RadioButton fresh = new RadioButton { Text = "按启动器设置新建生存地图", AutoSize = true };
    readonly RadioButton load = new RadioButton { Text = "读取存档", AutoSize = true };
    readonly Label summary = Caption("");
    readonly Label runtime = Caption("");
    readonly TextBox source = new TextBox { ReadOnly = true, Dock = DockStyle.Fill };
    readonly TextBox alias = new TextBox { MaxLength = 63, Width = 150 };
    readonly ComboBox room = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown };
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
    readonly Button begin = new Button { Text = "立即开始", AutoSize = true };
    readonly Button join = new Button { Text = "加入房间", AutoSize = true };
    readonly Button export = new Button { Text = "导出队友席位包", AutoSize = true };
    readonly Button save = new Button { Text = "保存并拉回本地，继续游戏", AutoSize = true };
    readonly Button fetch = new Button { Text = "取回最近存档", AutoSize = true };
    readonly Button copy = new Button { Text = "复制存档 ID", AutoSize = true };
    readonly Button find = new Button { Text = "查找本机活动房间", AutoSize = true };
    readonly Button attach = new Button { Text = "接管已有房间", AutoSize = true };
    readonly Button pause = new Button { Text = "全员暂停", AutoSize = true };
    readonly Button finish = new Button { Text = "保存并结束房间", AutoSize = true };
    readonly Button cancel = new Button { Text = "取消开房", AutoSize = true };
    readonly Button abandon = new Button { Text = "放弃未保存进度并关房", ForeColor = Color.DarkRed, AutoSize = true };
    readonly TextBox log = new TextBox {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill
    };
    readonly CancellationTokenSource closing = new CancellationTokenSource();
    Preparation preparing;
    Task download = Task.CompletedTask;
    string downloaded;
    enum Phase { Idle, Starting, Lobby, Playing, Paused, Empty, EmptyPaused, Voting, VotingEnding, Ending, Final, Closed, Cancelled, Won, Lost, Abandoned }
    static bool Terminal(Phase state) =>
        state is Phase.Final or Phase.Closed or Phase.Cancelled or Phase.Won or Phase.Lost or Phase.Abandoned;
    Phase phase;
    bool saving, exporting, controlling;
    bool preferNumber = true, attached, hostTaken, lobbyReturn, recallOnly, cancelling, abandoning;
    string emptyVote;
    // This tracks only the scope of the text in the password box. A
    // launcher's default or a different room's password is never evidence
    // of the existing lobby password, even on the same SSH server.
    struct PasswordScope
    {
        string server, roomId;
        internal bool Generated;
        internal void Bind(string host, string id) { server = host; roomId = id; }
        internal bool Matches(string host, string id) => roomId != null && roomId == id && server == host;
    }
    PasswordScope passwordScope;
    int commandVersion;
    int Limit => timed.Checked ? (int)ticks.Value : 0;
    bool Empty => phase == Phase.Empty || phase == Phase.EmptyPaused;
    bool Active => phase == Phase.Playing || phase == Phase.Paused || Empty;
    bool Voting => phase == Phase.Voting || phase == Phase.VotingEnding;
    bool OpenLobby => phase == Phase.Lobby && !recallOnly;
    bool CanReturn => (Active || Voting || (phase == Phase.Lobby && !hostTaken && lobbyReturn)) &&
        TABMP.MP.NativeRecall.Enabled;
    bool CanAbandon => Voting && emptyVote != null && !saving && !controlling && !exporting;

    internal CloudHost(JoinRoom.Window guest, Func<string, string> read)
    {
        this.guest = guest;
        this.read = read;
        ReadSetup();
        password.Text = Setting("ROLE") == "host" ? Setting("PASSWORD") : "";
        alias.Text = guest.Alias;
        Text = "TABMP 云端开房 v4.4.11";
        Dock = DockStyle.Fill;
        AutoScaleMode = AutoScaleMode.None;
        Padding = new Padding(12, 6, 12, 10);
        stateText.Name = "status";
        summary.Name = runtime.Name = inviteHint.Name = "hint";
        start.Name = join.Name = begin.Name = "primary";
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 15, AutoScroll = true };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(fields);
        modes.Controls.AddRange(new Control[] { fresh, load });
        Wide(fields, 0, modes);
        Wide(fields, 1, summary);
        fields.Controls.Add(sourceLabel, 0, 2);
        fields.Controls.Add(source, 1, 2);
        var sources = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        sources.Controls.AddRange(new Control[] { local, cloud, browse, latest, folder });
        Wide(fields, 3, sources);
        var settings = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        timed.CheckedChanged += delegate { RefreshButtons(); };
        ticks.ValueChanged += delegate { RefreshButtons(); };
        settings.Controls.AddRange(new Control[] { Caption("SSH 别名"), alias, Caption("人数上限"), players,
            timed, ticks, duration });
        Wide(fields, 4, settings);
        Wide(fields, 5, Caption("共享基地 · 房主入场后可提前开始，空位留给中途加入的队友。"));
        Wide(fields, 6, runtime);
        var invitation = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        invitation.Controls.AddRange(new Control[] { byNumber, Caption("房间号"), code, copyInvite, inviteHint });
        Wide(fields, 7, invitation);
        var passwords = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        passwords.Controls.AddRange(new Control[] { Caption("房间密码"), password, showPassword, copyPassword, generate });
        Wide(fields, 8, passwords);
        fields.Controls.Add(Caption("存档 ID"), 0, 9);
        fields.Controls.Add(room, 1, 9);
        Wide(fields, 10, Caption("存档 ID 供房主接管或取档。开房中断后可查找当前 SSH 别名下的活动房间。请另存密码。"));
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        actions.Controls.AddRange(new Control[] { start, join, begin, export, copy, find, attach });
        Wide(fields, 11, actions);
        var controls = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        controls.Controls.AddRange(new Control[] { pause, save, fetch, finish, cancel, abandon });
        Wide(fields, 12, controls);
        Wide(fields, 13, stateText);
        log.MinimumSize = new Size(0, 74);
        Wide(fields, 14, log);
        for (int i = 0; i < fields.RowCount - 1; ++i) fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string saveDir = Setting("SAVEDIR");
        local.Click += delegate { Pick(saveDir.Length > 0 ? saveDir : Path.Combine(documents, "My Games", "They Are Billions", "Saves")); };
        cloud.Click += delegate { Pick(Path.Combine(documents, "TABMP", "CloudSaves")); };
        browse.Click += delegate { Pick(null); };
        latest.Click += delegate { SelectDownloaded(); };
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
        password.TextChanged += delegate {
            passwordScope = default;
            if (attached && (OpenLobby || Active || Voting)) passwordScope.Bind(alias.Text.Trim(), room.Text);
            RefreshButtons();
        };
        showPassword.CheckedChanged += delegate { password.UseSystemPasswordChar = !showPassword.Checked; };
        copyPassword.Click += delegate { CopySecret(false); };
        copyInvite.Click += delegate { CopySecret(true); };
        generate.Click += delegate { GeneratePassword(); };
        ConfigureInvitation();
        start.Click += StartRoom;
        find.Click += FindRoom;
        attach.Click += StartRoom;
        join.Click += Join;
        begin.Click += BeginGame;
        export.Click += ExportSeats;
        pause.Click += ControlRoom;
        finish.Click += ControlRoom;
        abandon.Click += AbandonRoom;
        cancel.Click += ControlRoom;
        save.Click += delegate { if (!saving && Active) download = Retrieve(true); };
        fetch.Click += delegate { if (!saving) download = Retrieve(false); };
        room.TextChanged += DownloadContextChanged;
        alias.TextChanged += DownloadContextChanged;
        RestoreId();
        Disposed += delegate { closing.Cancel(); };
        RefreshButtons();
        if (count > 6) Report("主启动器选择了 " + count + " 人。云端支持 1 至 6 人，请调整人数后开房。");
        if (!hasSettings) Report("要新建地图，请先在主启动器设置生存地图，然后从“云端房间”进入。");
        Report("存档下载到“文档\\TABMP\\CloudSaves”的独立目录。下次可选择其中的 TABMP_Rec.zxsav 续玩。");
    }

    void ReadSetup()
    {
        quick = Choice("QUICK", 0, 1, 2);
        delay = Choice("DELAY", 0, 3, 6, 9);
        threads = Choice("THREADS", 0, 2, 3, 4, 6, 8);
        independent = Setting("MULTI") == "1";
        hasSettings = Setting("MODE") == "new" || Setting("MODE") == "load";
    }

    internal void RefreshProfile(Dictionary<string, string> previous)
    {
        if (InUse) return;
        ReadSetup();
        bool ChangedKey(string key) =>
            (previous.TryGetValue("TABMP_CLOUD_" + key, out var value) ? value : "") != Setting(key);
        if (ChangedKey("PLAYERS"))
        {
            int count = Choice("PLAYERS", 1, 2, 3, 4, 5, 6, 7, 8);
            players.Maximum = Math.Max(6, count);
            players.Value = count;
        }
        if (ChangedKey("SAVE") || ChangedKey("MODE"))
        {
            source.Text = Setting("SAVE");
            fresh.Checked = Setting("MODE") == "new" && source.TextLength == 0;
            load.Checked = !fresh.Checked;
        }
        if (ChangedKey("ROLE") || ChangedKey("PASSWORD"))
        {
            showPassword.Checked = false;
            password.Text = Setting("ROLE") == "host" ? Setting("PASSWORD") : "";
            ConfigureInvitation();
        }
        RefreshButtons();
    }

    string Setting(string key) => read("TABMP_CLOUD_" + key) ?? "";

    // Keep the old pointers for compatibility. They cannot be the only
    // record: a second launch can overwrite pending before the first is ready.
    static string IdPath(string host, bool pending, bool legacy = false)
    {
        string directory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (directory.Length == 0) throw new IOException("未找到应用数据目录。");
        string root = Path.Combine(directory, "TABMP", "CloudRooms");
        return Path.Combine(legacy ? root : Path.Combine(root, "native"),
            (pending ? "pending-" : "last-") + RoomTunnel.Alias(host) + ".txt");
    }

    static bool ValidId(string id) => Regex.IsMatch(id, @"\A[a-f0-9]{32}\z");

    static string ReadId(string file)
    {
        if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 ||
            new FileInfo(file).Length != 32) return null;
        string id = File.ReadAllText(file);
        return ValidId(id) ? id : null;
    }

    static string RequestDir(string host) => Path.Combine(Path.GetDirectoryName(IdPath(host, false)),
        "requests-" + RoomTunnel.Alias(host) + ".ids");

    static void WriteId(string file, string id)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        string temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, id, Encoding.ASCII);
            if (File.Exists(file)) File.Replace(temp, file, null);
            else File.Move(temp, file);
        }
        finally { File.Delete(temp); }
    }

    static void StoreId(string host, string id, bool pending)
    {
        if (!ValidId(id)) throw new ArgumentException("存档 ID 无效。");
        string file = IdPath(host, pending);
        string directory = RequestDir(host);
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("开房记录目录不可用。");
        // Migrate old single-pointer requests before replacing either file.
        // A verified attach can also point to a request made on another PC.
        string previous = ReadId(file);
        if (previous != null && previous != id)
        {
            string old = Path.Combine(directory, previous + ".txt");
            if (ReadId(old) != previous) WriteId(old, previous);
        }
        string record = Path.Combine(directory, id + ".txt");
        if (ReadId(record) != id) WriteId(record, id);
        WriteId(file, id);
    }

    static IEnumerable<string> KnownIds(string host)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in new[] { IdPath(host, false), IdPath(host, true) })
        {
            string current = ReadId(path);
            if (current != null && seen.Add(current)) yield return current;
        }
        var directory = new DirectoryInfo(RequestDir(host));
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) yield break;
        foreach (var file in directory.GetFiles("*.txt").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            string id = Path.GetFileNameWithoutExtension(file.Name);
            if (ValidId(id) && seen.Add(id) && ReadId(file.FullName) == id)
                yield return id;
        }
    }

    void RestoreId()
    {
        if (closing.IsCancellationRequested) return;
        room.Items.Clear();
        room.Text = "";
        try
        {
            string host = alias.Text.Trim();
            // Only read the old pointer. A legacy launcher must never
            // automatically select a newly opened native room.
            foreach (string id in KnownIds(host)) room.Items.Add(id);
            string legacy = ReadId(IdPath(host, false, legacy: true));
            if (legacy != null && !room.Items.Contains(legacy)) room.Items.Add(legacy);
            if (room.Items.Count != 0) room.SelectedIndex = 0;
        }
        catch (ArgumentException) { } // The alias may be only partially typed.
        catch (Exception) { Report("未能读取上次的存档 ID，请手动粘贴。"); }
    }

    void RememberId(string id, bool pending = false)
    {
        try
        {
            StoreId(alias.Text.Trim(), id, pending);
            if (!room.Items.Contains(id)) room.Items.Add(id);
        }
        catch (Exception)
        {
            if (pending) throw new IOException("无法保留本机开房记录，尚未启动房间。请检查本机磁盘和目录权限。");
            Report("未能记住本局存档 ID，请手动复制留存。");
        }
    }

    async void FindRoom(object sender, EventArgs e)
    {
        if (phase != Phase.Idle || saving || exporting || controlling) return;
        try
        {
            controlling = true;
            RefreshButtons();
            string host = RoomTunnel.Alias(alias.Text.Trim());
            Report("正在核对本机开房记录，不会自动接管或关闭房间。");
            string id = await Task.Run(() => FindKnown(host, closing.Token));
            if (closing.IsCancellationRequested) return;
            if (id == null)
            {
                Report("未找到本机已就绪的活动房间。如云端仍在准备，请稍后重试。");
                return;
            }
            if (!room.Items.Contains(id)) room.Items.Add(id);
            room.SelectedItem = id;
            Report("已选中本机的活动房间。点击“接管已有房间”后可加入、重返或关房。");
        }
        catch (Exception error) { Report("查找房间未完成。" + error.Message); }
        finally { controlling = false; RefreshButtons(); }
    }

    int Choice(string key, params int[] choices)
    {
        return int.TryParse(Setting(key), NumberStyles.None, CultureInfo.InvariantCulture, out int value) &&
            Array.IndexOf(choices, value) >= 0 ? value : choices[0];
    }

    byte[] NewMap()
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

    void DownloadContextChanged(object sender, EventArgs e)
    {
        // A local copy remains available through the file picker. The
        // shortcut must never switch colonies when the host changes rooms.
        downloaded = null;
        if (sender == alias) RestoreId();
        RefreshButtons();
    }

    void SelectDownloaded()
    {
        if (downloaded == null) return;
        if (!File.Exists(downloaded) || !File.Exists(Path.ChangeExtension(downloaded, ".zxcheck")))
        {
            downloaded = null;
            RefreshButtons();
            Report("找不到本次下载的存档或同名校验文件。请重新取回存档，或在“云端存档”中选择完整的存档。");
            return;
        }
        SelectSave(downloaded);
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
        control.Margin = new Padding(3, 3, 3, 3);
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
        passwordScope.Generated = true;
    }

    void ConfigureInvitation()
    {
        if (phase != Phase.Idle) return;
        byNumber.Checked = configured && preferNumber && players.Value > 1;
        if (byNumber.Checked && password.TextLength == 0) GeneratePassword();
        if (!byNumber.Checked && passwordScope.Generated) password.Clear();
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
        bool idle = !InUse && !guest.Busy;
        bool available = !saving && !controlling && !exporting;
        bool hasId = ValidId(room.Text);
        bool numbered = byNumber.Checked;
        bool hasPassword = password.TextLength != 0;
        byNumber.Enabled = idle && configured && players.Value > 1;
        password.ReadOnly = !idle && !(attached && (OpenLobby || (numbered && (Active || Voting))));
        generate.Enabled = idle && numbered;
        copyPassword.Enabled = hasPassword && !recallOnly;
        code.Enabled = numbered && !recallOnly;
        copyInvite.Enabled = numbered && (OpenLobby || Active || phase == Phase.Voting) && !controlling && code.TextLength == 8 && hasPassword;
        inviteHint.Text = recallOnly ? "仅限原玩家凭回席记录重返。" :
            players.Value == 1 ? "单人房无需邀请，密码可选。" :
            !numbered ? (configured ? "使用席位 ZIP，密码可选。" : "未配置房间号服务，使用席位 ZIP。") :
            phase == Phase.Lobby ? (attached ? "请确认原密码，再复制邀请。" : "将邀请私发给队友即可。") :
            Active || phase == Phase.Voting ? (attached ? "填写原密码后可复制邀请。" : "有空位时队友可中途加入。") :
            phase != Phase.Idle ? "当前不可邀请。" :
            hasPassword ? "开房后可复制房间号和密码。" : "请输入密码或随机生成。";
        alias.ReadOnly = !idle;
        room.Enabled = idle;
        fresh.Enabled = idle && hasSettings;
        load.Enabled = idle;
        source.Enabled = !fresh.Checked && !attached;
        bool setup = phase == Phase.Idle && !attached;
        modes.Visible = setup;
        sourceLabel.Visible = source.Visible = setup && !fresh.Checked;
        local.Visible = cloud.Visible = browse.Visible = latest.Visible = setup && !fresh.Checked;
        summary.Visible = runtime.Visible = setup || attached;
        runtime.Text = attached ? "已接管现有房间。输入延迟和模拟线程沿用开房时的设置。" :
            "输入延迟 " + (delay == 0 ? "尽快执行" : delay + " 帧") +
            " · 云端模拟 " + (threads == 0 ? "自动，按服务器配额" : Math.Min(threads, 4) + " 线程") +
            "（最多 4 线程） · 所有队友都会收到开局副本。";
        string quickText = new[] { "", " · 快速开局（解锁科技）", " · 快速开局（不解锁科技）" }[quick];
        summary.Text = attached ? "本局使用云端已有的地图与游戏规则，当前电脑的开局设置不会覆盖它们。" :
            !fresh.Checked ? "仅读取共享基地存档和同名校验文件，沿用原地图。" + quickText :
            independent ? "主启动器已选择独立基地。请改为共享基地后重新打开云端房间，或选择共享基地存档。" :
            Setting("NAME") + " · " + Setting("MAP_TEXT") + " · 地图 ×" +
            (Choice("SCALE", 4, 5, 6, 7, 8) / 4.0).ToString("0.##", CultureInfo.InvariantCulture) +
            " · " + (Setting("SEED").Length == 0 ? "随机种子" : "种子 " + Setting("SEED")) +
            quickText +
            "\r\n地图和开局规则可在左侧“开局设置”中调整。";
        local.Enabled = cloud.Enabled = browse.Enabled = players.Enabled = timed.Enabled = idle;
        ticks.Enabled = timed.Checked && idle;
        int seconds = Limit / 30;
        duration.Text = timed.Checked ? $"约 {seconds / 60} 分 {seconds % 60:D2} 秒" : "不限时";
        stateText.Text = phase switch {
            Phase.Starting => preparing?.Label ?? "正在查询云端房间…",
            Phase.Lobby when recallOnly && CanReturn => "对局尚未开始。请点击“重返房间”使用本机回席记录，或取消开房。",
            Phase.Lobby when recallOnly => "本机没有匹配的回席记录。请在原电脑重返房间，或取消开房。",
            Phase.Lobby when hostTaken && numbered => "房主已入场。可立即开始，预留的空位允许队友中途加入。",
            Phase.Lobby when hostTaken => "房主已入场，正在等待队友。如果游戏已关闭，请等 1 号席位释放后重新加入。",
            Phase.Lobby when CanReturn => "1 号席位已释放。点击“重返房间”可回到原席位，无需重新输入密码。",
            Phase.Lobby => "正在等待全员入场。房主可加入 1 号席位，也可取消开房。",
            Phase.Playing => "对局进行中",
            Phase.Paused => "全员已暂停，可以保存进度。",
            Phase.Empty => "全员离线，游戏已冻结。可保存、结束或重返。离线满 10 分钟云端将尝试保存并关房。",
            Phase.EmptyPaused => "全员离线，回席后仍将暂停。可保存、结束或重返。离线满 10 分钟云端将尝试保存并关房。",
            Phase.Voting when emptyVote != null => "执政官投票中，全员离线。云端会保持等待，请重返房间完成投票。",
            Phase.VotingEnding when emptyVote != null => "全员离线，云端会等待投票。重返房间完成投票后，将尝试保存并结束。",
            Phase.Voting => "执政官投票中。请在游戏内完成投票，再保存或结束房间。",
            Phase.VotingEnding => "已请求结束房间。完成执政官投票后，云端将尝试保存并结束。",
            Phase.Ending when abandoning => "云端已确认放弃未保存进度，正在保留以前的存档并关闭房间。",
            Phase.Ending when cancelling => "正在取消开房，请等待服务器关闭房间…",
            Phase.Ending => "正在等待云端关闭房间…",
            Phase.Cancelled => "已取消开房，原存档保留。可重新开房。",
            Phase.Abandoned => "房间已关闭。未保存的进度已放弃，原存档和以前保存的版本均保留。",
            Phase.Won => "胜利！你们守住了基地，房间已结束。",
            Phase.Lost => "基地失守，本局失败，房间已结束。",
            Phase.Final or Phase.Closed => "房间已结束。",
            _ => "请新建房间，或填写存档 ID 接管已有房间。"
        };
        latest.Enabled = idle && downloaded != null;
        start.Text = fresh.Checked ? "新建并开房" : "上传并开房";
        start.Enabled = idle && players.Value <= 6 && (!numbered || hasPassword) &&
            (fresh.Checked ? hasSettings && !independent : source.TextLength > 0);
        copy.Enabled = hasId;
        find.Enabled = idle;
        attach.Enabled = idle && hasId;
        bool returning = CanReturn;
        join.Text = returning || recallOnly ? "重返房间" : "加入房间";
        join.Enabled = !guest.Busy && (returning ? available && hasId :
            OpenLobby && !hostTaken && !controlling && (!numbered || hasPassword));
        begin.Visible = numbered && OpenLobby;
        begin.Enabled = numbered && OpenLobby && hostTaken && available;
        start.Visible = find.Visible = attach.Visible = phase == Phase.Idle;
        generate.Visible = phase == Phase.Idle && numbered;
        join.Visible = phase != Phase.Idle;
        export.Visible = !numbered && phase == Phase.Lobby;
        export.Enabled = !numbered && OpenLobby && available && players.Value > 1;
        abandon.Visible = Voting && emptyVote != null;
        abandon.Enabled = CanAbandon;
        pause.Visible = save.Visible = Active || Voting;
        finish.Visible = Active || (Voting && emptyVote == null);
        cancel.Visible = phase == Phase.Lobby;
        cancel.Enabled = phase == Phase.Lobby && available;
        pause.Text = Empty ? "等待回席" : phase == Phase.Paused ? "全员继续" : "全员暂停";
        finish.Enabled = save.Enabled = Active && available;
        pause.Enabled = Active && !Empty && available;
        save.Text = Empty ? "保存并拉回本地，继续等待" :
            phase == Phase.Paused ? "保存并拉回本地，保持暂停" : "保存并拉回本地，继续游戏";
        fetch.Enabled = hasId && available && (idle || Active || Voting);
        Changed?.Invoke();
    }

    internal void OnClosing(object sender, FormClosingEventArgs e)
    {
        if (e.Cancel) return;
        string warning = phase == Phase.Lobby
            ? "关闭管理窗口后，房间仍会等待玩家。要停止等待，请先点“取消开房”。仍要关闭此窗口吗？"
            : Voting ? "执政官投票尚未完成。关闭管理窗口不会代投或保存当前进度。建议先回到游戏完成投票。仍要关闭此窗口吗？"
            : Empty ? "关闭管理窗口会中断传输和自动下载。离线满 10 分钟后云端将尝试保存并关房。仍要关闭此窗口吗？"
            : phase == Phase.Starting ? "关闭窗口会中断本机操作。若服务器已经收到开房请求，稍后可查找本机活动房间并接管。仍要关闭此窗口吗？"
            : "关闭会中断传输和自动下载。要正常结束对局，请用“保存并结束房间”。仍要关闭此窗口吗？";
        if (InUse && e.CloseReason == CloseReason.UserClosing &&
            MessageBox.Show(sender as Form ?? FindForm(), warning, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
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

    async void Join(object sender, EventArgs e)
    {
        if (!join.Enabled) return;
        try
        {
            bool returning = CanReturn;
            if (returning && !JoinRoom.CanRecover(room.Text))
            {
                if (phase == Phase.Lobby)
                {
                    lobbyReturn = false;
                    RefreshButtons();
                    Report(recallOnly ? stateText.Text : "本机回席资料已失效。请核对开房时的原密码，再点击“加入房间”。");
                    return;
                }
                Report(Voting ? "本机没有可用的回席资料。请从原电脑重返上局，并在游戏内完成投票。" :
                    "本机没有可用的回席资料。你仍可管理房间、保存进度或结束对局。");
                return;
            }
            await guest.EnterHost(RoomTunnel.Alias(alias.Text.Trim()), room.Text, password.Text, returning, Report);
        }
        catch (Exception error) { Report("未能加入房间。" + error.Message); }
    }

    async void BeginGame(object sender, EventArgs e)
    {
        if (!begin.Enabled || !OpenLobby || !hostTaken || !byNumber.Checked || controlling) return;
        try
        {
            controlling = true;
            commandVersion++;
            RefreshButtons();
            string host = RoomTunnel.Alias(alias.Text.Trim()), id = room.Text;
            var reply = await Task.Run(() => Remote(host, "begin", id, null));
            if (!reply.BeginAccepted) throw new IOException("未收到云端确认，请检查房间状态。");
            // Only a new status poll can confirm the actual game boundary.
            Report("已请求立即开始。未到场的队友可凭房间号和密码中途加入。");
        }
        catch (Exception error) { Report("未确认提前开局。" + error.Message); }
        finally { controlling = false; RefreshButtons(); }
    }

    async void ExportSeats(object sender, EventArgs e)
    {
        if (!OpenLobby || byNumber.Checked || exporting || players.Value < 2) return;
        string id = room.Text;
        using (var picker = new FolderBrowserDialog {
            Description = "选择本机私人目录。将新建本局子目录，请将各自的席位 ZIP 单独发给对应队友。",
            ShowNewFolderButton = true
        })
        {
            if (picker.ShowDialog(this) != DialogResult.OK || !OpenLobby || room.Text != id) return;
            try
            {
                exporting = true;
                RefreshButtons();
                string host = RoomTunnel.Alias(alias.Text.Trim()), directory = picker.SelectedPath;
                int count = (int)players.Value;
                Report($"正在核对本局并下载第 2 至 {count} 号席位包…");
                string folder = await Task.Run(() => DownloadSeats(host, id, count, directory));
                Report("席位包已导出到 " + folder + "。每人只发对应的一个 ZIP，请勿公开分享。");
            }
            catch (Exception error) { Report("未导出席位包。" + error.Message); }
            finally { exporting = false; RefreshButtons(); }
        }
    }

    string DownloadSeats(string host, string id, int count, string directory)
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
                // Timed and untimed managed rooms both use explicit Finish.
                JoinRoom.CheckInvitedSeat(paths[slot], slot, count, 0);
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
        // Match the helper's fixed diagnostics exactly. A language or path
        // filter alone could still allow user-supplied text into the log.
        static readonly string[] KnownErrors = {
            "无效的存档 ID。", "无效的请求。", "开房记录过多，请分批查询。",
            "必须明确确认放弃本次无人投票期间的未保存进度。", "无效的人数或帧数。", "无效的延迟或线程数。",
            "不支持的云端命令。", "云端目录不可用。", "存档 ID 已被使用。",
            "请检查新游戏名称、种子和地图设置。", "上传失败，请检查存档名称、大小和校验文件。",
            "未找到对应存档。", "此房间缺少新版标记，请使用原版管理窗口或取回已有存档。", "缺少开局存档。",
            "新游戏设置目录无效。", "开局存档不完整。", "此存档 ID 已开过房间，请重新上传。",
            "临时密码文件尚未释放。", "请检查房间密码长度和字符。", "服务器缺少开房工具。",
            "本次未开房。服务器已有房间。若是你开的，请点“查找本机活动房间”，再点“接管已有房间”。",
            "本次未开房。上一间房的席位尚未释放，请稍后重试。若一直如此，请联系服务器管理员。",
            "本次未开房。云端游戏端口已被占用，请联系服务器管理员。",
            "本次未开房。服务器磁盘空间不足，至少需要 5500 MiB 可用空间。",
            "仅支持房间号邀请的房间提前开始。", "未能提前开始。请先让房主入场，再确认房间仍在等候。",
            "本次未开房。服务器可用内存不足，请释放到 4.1 GiB 以上再试。",
            "房间未能正常运行，请检查云端运行日志。", "云端未解锁该地图，请选择幽深森林或改用本地存档。",
            "云端暂不支持独立基地，请选择共享基地存档。", "云端生成地图或读取存档失败，请核对设置与存档。",
            "末帧归档暂未确认，请保留存档 ID 并点击“取回最近存档”重试。",
            "本局已结束。", "同名归档内容不一致。", "房间尚未完成关房。", "没有待恢复的归档。",
            "请等本局容器完全停止后重试。",
            "暂无可下载的存档。", "未找到对应版本。", "无法确认放弃未保存进度的状态。", "无法确认本局胜负。",
            "末帧存档信息不完整。", "房间尚未就绪，请稍后重试。", "无法确认取消开房的状态。",
            "上一次保存尚未完成，请稍后重试。", "房间容器不可用。", "房间记录无效。", "房间记录不匹配。",
            "房间已关闭，请取回最近一次存档。", "房间容器已关闭或归属不匹配。",
            "房主席位与本局不匹配，请重新接管房间。", "执政官投票中，请先在游戏内完成投票，再保存或结束房间。",
            "全员离线，游戏已冻结，请等玩家回席后再暂停或继续。", "无法读取房间状态。", "无法读取房间参数。",
            "房间号无效。", "请确认房间状态，对局开始后请使用保存并结束房间。",
            "房间正在关闭，请取回此前保存的版本。", "对局尚未开始，请等待所有玩家入场后再保存。",
            "对局尚未开始，请等待所有玩家入场。", "未确认放弃未保存进度。房间状态可能已变化，请重新查看房间。",
            "房间尚未确认操作，请刷新状态后重试。", "无法创建保存请求。",
            "本次保存失败或超时，可重试或取回之前的存档。", "没有可归档的保存版本。", "未能完整读取存档。",
            "无效的存档大小。", "存档版本不完整。", "无法确认已归档的存档版本。",
            "无法核对末帧存档标记。", "末帧存档标记响应无效。",
        };

        internal static string Failure(string stderr)
        {
            foreach (var line in stderr.Split('\n'))
            {
                string value = line.TrimEnd('\r');
                foreach (var message in KnownErrors)
                    if (message == value) return message;
            }
            return "云服务器未完成请求，请检查房间状态和存档是否可用。";
        }

        internal static bool Declined(string message) =>
            message.StartsWith("本次未开房。", StringComparison.Ordinal) && Array.IndexOf(KnownErrors, message) >= 0;

        internal Phase State;
        internal int Count, Ticks;
        internal string Code, EmptyVote, MatchId, EdgeStatus;
        internal bool BeginAccepted, FinishFailed, HostTaken, HostRecall, ArchiveUnconfirmed;

        internal void Read(string line)
        {
            switch (line)
            {
                case "TABMP_STARTING": BeginAccepted = true; return;
                case "TABMP_LOBBY": State = Phase.Lobby; return;
                case "TABMP_RUNNING": State = Phase.Playing; return;
                case "TABMP_PAUSED": State = Phase.Paused; return;
                case "TABMP_EMPTY":
                    if (State == Phase.Playing) State = Phase.Empty;
                    else if (State == Phase.Paused) State = Phase.EmptyPaused;
                    return;
                case "TABMP_NO_MATCH": MatchId = ""; return;
                case "TABMP_ENDING": State = Phase.Ending; return;
                // The optional ballot marker follows the original status
                // line. Never treat a pending finish as a completed save.
                case "TABMP_VOTING":
                    if (State == Phase.Ending) State = Phase.VotingEnding;
                    else if (State == Phase.Playing || State == Phase.Paused || State == Phase.Empty || State == Phase.EmptyPaused)
                        State = Phase.Voting;
                    return;
                case "TABMP_FINAL": State = Phase.Final; return;
                case "TABMP_WON": State = Phase.Won; return;
                case "TABMP_LOST": State = Phase.Lost; return;
                case "TABMP_CANCELLED": State = Phase.Cancelled; return;
                case "TABMP_ABANDONED": State = Phase.Abandoned; return;
                case "TABMP_CLOSED": if (!Terminal(State)) State = Phase.Closed; return;
                case "TABMP_HOST_TAKEN": HostTaken = true; return;
                case "TABMP_EDGE_PUBLIC": EdgeStatus = "分发机与游戏主机通过公网连接。"; return;
                case "TABMP_EDGE_NETBIRD": EdgeStatus = "分发机与游戏主机通过 NetBird 连接。"; return;
                case "TABMP_EDGE_RECONNECTING": EdgeStatus = "分发机与游戏主机正在重新连接。"; return;
                case "TABMP_EDGE_DIRECT": EdgeStatus = "分发机未接通，本局使用游戏主机直连。"; return;
                case "TABMP_HOST_RECALL": HostRecall = State == Phase.Lobby; return;
                case "TABMP_FINISH_FAILED": FinishFailed = true; return;
            }
            if (line.StartsWith("TABMP_MATCH ", StringComparison.Ordinal))
            {
                string id = line.Substring("TABMP_MATCH ".Length);
                if (ValidId(id)) MatchId = id;
                return;
            }
            if (line.StartsWith("TABMP_VOTING_EMPTY ", StringComparison.Ordinal))
            {
                string token = line.Substring("TABMP_VOTING_EMPTY ".Length);
                if ((State == Phase.Voting || State == Phase.VotingEnding) && ValidVacancy(token))
                    EmptyVote = token;
                return;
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

    // One instance per launch. The SSH reader advances the stage without
    // touching controls. Only the UI thread renders the local elapsed time.
    sealed class Preparation
    {
        enum Stage { Upload, Waiting, Runtime, World, Engine, Seats }
        readonly bool newMap;
        readonly Stopwatch clock = Stopwatch.StartNew();
        volatile Stage stage;

        internal Preparation(bool newMap) { this.newMap = newMap; }
        internal void Uploaded() { stage = Stage.Waiting; }

        internal void Read(string line)
        {
            Stage next = line switch {
                "TABMP_PREP_RUNTIME" => Stage.Runtime,
                "TABMP_PREP_WORLD" => Stage.World,
                "TABMP_PREP_ENGINE" => Stage.Engine,
                "TABMP_PREP_SEATS" => Stage.Seats,
                _ => Stage.Upload
            };
            if (next > stage) stage = next;
        }

        internal string Activity => stage switch {
            Stage.Upload => newMap ? "正在提交地图设置" : "正在校验并上传本地存档",
            Stage.Runtime => "正在准备云端运行环境",
            Stage.World => newMap ? "正在生成生存地图" : "正在载入开局存档",
            Stage.Engine => "正在启动云端游戏引擎",
            Stage.Seats => "正在准备玩家席位和连接入口",
            _ => "正在等待云端房间就绪"
        };

        internal static string Duration(TimeSpan elapsed) => elapsed.TotalMinutes < 1
            ? $"{elapsed.Seconds} 秒" : $"{(int)elapsed.TotalMinutes} 分 {elapsed.Seconds:D2} 秒";
        internal string Elapsed => Duration(clock.Elapsed);
        internal string Label => Activity + "…  已用 " + Elapsed;

        internal static string LocalFailure(Exception error) => error switch {
            FileNotFoundException file when file.FileName != null => "未找到开房所需文件，请检查游戏组件和存档。",
            DirectoryNotFoundException or PathTooLongException or UnauthorizedAccessException =>
                "无法访问开房所需目录，请检查游戏和存档目录的权限。",
            System.ComponentModel.Win32Exception => "未能启动云端连接工具，请检查本机的 SSH 配置。",
            _ => error.Message
        };
    }

    // An automatic empty-room finish may fail between polls without ever
    // entering Ending. A manual finish still gets its own acknowledgement,
    // even if the previous failure flag was cleared and set between polls.
    void ReportFinishFailure(Reply reply, ref bool previouslyFailed)
    {
        bool first = reply.FinishFailed && !previouslyFailed;
        previouslyFailed = reply.FinishFailed;
        if ((phase == Phase.Ending || phase == Phase.VotingEnding) && !cancelling &&
            reply.State is Phase.Playing or Phase.Paused or Phase.Empty or Phase.EmptyPaused)
            Report("最后一帧未保存，房间仍在运行。请检查进度后重试。");
        else if (first)
            Report(reply.State is Phase.Empty or Phase.EmptyPaused
                ? "上次关房时未能保存，房间仍保留。全员离线满 10 分钟后云端会自动重试，也可重返或手动保存。"
                : "上一次结束房间未能保存。");
    }

    void ReportEdge(Reply reply, ref string previous)
    {
        if (reply.EdgeStatus == null || previous == reply.EdgeStatus) return;
        previous = reply.EdgeStatus;
        Report(previous);
    }

    void ChangePhase(Phase next)
    {
        if (closing.IsCancellationRequested || phase == next) return;
        bool ended = Terminal(phase);
        phase = next;
        if (next != Phase.Lobby) recallOnly = false;
        if (!Voting) emptyVote = null;
        if (next == Phase.Idle)
        {
            bool clearPassword = ended && (passwordScope.Generated || attached);
            attached = hostTaken = lobbyReturn = cancelling = abandoning = false;
            code.Clear();
            showPassword.Checked = false;
            if (clearPassword) password.Clear();
            ConfigureInvitation();
            return;
        }
        RefreshButtons();
        if (OpenLobby)
        {
            if (attached) Report("接管不会取回密码。如有密码，请在上方填写或核对开房时的原密码。");
            Report((hostTaken || CanReturn ? stateText.Text : "房间已就绪。点击“加入房间”使用房主席位 1。") + (players.Value == 1 ? "" :
                byNumber.Checked ? "点击“复制邀请”，队友凭房间号和密码加入。" : "请将其余席位包分别发给队友。"));
        }
        if (Active || Voting || next == Phase.Ending || recallOnly)
            Report(stateText.Text);
        if (Voting && CanReturn)
            Report("若已退出游戏，请在原电脑点击“重返房间”。投票期间可以取回此前已保存的版本。");
        if (Voting)
            Report("投票完成前无法保存当前进度。即使全员离线，房间也会继续等待原玩家回来投票。");
    }

    // The engine can open a ballot after the last status poll or while
    // the user is confirming an operation. Refresh immediately and keep
    // the room attached. Ignore pre-request status replies in flight.
    sealed class VotePending : IOException { }
    sealed class EmptyHold : IOException { }
    void OnVotePending()
    {
        if (!Active) return;
        commandVersion++;
        ChangePhase(Phase.Voting);
    }

    static bool ValidVacancy(string value) => value != null &&
        Regex.IsMatch(value, @"\A[a-f0-9]{32}\z") && value != new string('0', 32);

    async void AbandonRoom(object sender, EventArgs e)
    {
        if (!CanAbandon) return;
        string id = room.Text, vacancy = emptyVote;
        if (MessageBox.Show(this,
            "所有玩家已离线，执政官投票尚未完成。房间会保持等待，你可以重返房间投票后再保存。\r\n\r\n" +
            "如现在关闭，本局自上次保存以来的进度将永久丢失。原存档和此前保存的版本会保留。\r\n\r\n" +
            "确定放弃未保存进度并关闭本局吗？", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        // The prompt can stay open across a return or even another ballot.
        // Consent applies only to the exact continuously vacant interval.
        if (!CanAbandon || room.Text != id || emptyVote != vacancy)
        {
            Report("房间状态已变化，未发送放弃进度请求。");
            return;
        }
        try
        {
            controlling = true;
            commandVersion++;
            RefreshButtons();
            string host = RoomTunnel.Alias(alias.Text.Trim());
            var reply = await Task.Run(() => Remote(host, "abandon", id, null, vacancy: vacancy));
            if (reply.State != Phase.Ending) throw new IOException("未收到服务器确认。");
            if (Voting && room.Text == id && emptyVote == vacancy)
            {
                abandoning = true;
                ChangePhase(Phase.Ending);
            }
        }
        catch (Exception error)
        {
            emptyVote = null;
            Report("未确认放弃进度，将重新查询房间状态。" + error.Message);
        }
        finally { controlling = false; RefreshButtons(); }
    }

    async void ControlRoom(object sender, EventArgs e)
    {
        bool cancelLobby = sender == cancel;
        bool CanControl() => (cancelLobby ? phase == Phase.Lobby : Active && (!Empty || sender == finish)) &&
            !saving && !controlling && !exporting;
        if (!CanControl()) return;
        string id = room.Text;
        string action = cancelLobby ? "cancel" : sender == finish ? "finish" : phase == Phase.Paused ? "resume" : "pause";
        if (cancelLobby && MessageBox.Show(this,
            "取消后所有等待中的玩家都会断开，本局邀请失效。游戏尚未开始，没有对局进度需要保存，原存档会保留。确定取消开房吗？",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        if (action == "finish" && MessageBox.Show(this,
            "保存成功后将结束所有玩家的对局并下载最终存档。\r\n" +
            "所有玩家尚未执行的排队指令都不会写入存档。若要保留操作，请先继续游戏并等待执行完毕。\r\n确定保存并结束吗？", Text,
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
        catch (VotePending) { OnVotePending(); }
        catch (EmptyHold)
        {
            // The last player left before a manual pause/resume was
            // acknowledged. Do not wait for a slow status poll to disable it.
            if (room.Text == id && Active && !Empty)
                ChangePhase(phase == Phase.Paused ? Phase.EmptyPaused : Phase.Empty);
            Report("全员离线，未更改手动暂停状态。请等玩家回席后再暂停或继续。");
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
        // Keep this across temporary polling errors, but start fresh on attach.
        bool previouslyFailed = false;
        string lastEdge = null;
        while (!closing.IsCancellationRequested)
        {
            // The long-running session notifies us immediately on clean
            // shutdown. A lost SSH connection does not end the remote game.
            if (launch != null && launch.IsCompleted)
            {
                try
                {
                    Phase last = (await launch).State;
                    return Terminal(last) ? last : Phase.Closed;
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
                        if (Terminal(reply.State))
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
                            if (!passwordScope.Matches(host, id)) password.Clear();
                            if (reply.Count > 0)
                            {
                                players.Value = reply.Count;
                                timed.Checked = reply.Ticks != 0;
                                if (timed.Checked) ticks.Value = reply.Ticks;
                            }
                            RememberId(id);
                            Report("已接管本局的房主控制。");
                        }
                        ReportEdge(reply, ref lastEdge);
                        ReportFinishFailure(reply, ref previouslyFailed);
                        bool canReclaim = reply.State == Phase.Lobby && !reply.HostTaken && JoinRoom.CanRecover(id);
                        if (reply.State == Phase.Lobby &&
                            (hostTaken != reply.HostTaken || lobbyReturn != canReclaim || recallOnly != reply.HostRecall))
                        {
                            hostTaken = reply.HostTaken;
                            lobbyReturn = canReclaim;
                            recallOnly = reply.HostRecall;
                            if (phase == Phase.Lobby)
                            {
                                RefreshButtons();
                                Report(stateText.Text);
                            }
                        }
                        bool vacancyChanged = emptyVote != reply.EmptyVote;
                        emptyVote = reply.EmptyVote;
                        bool same = phase == reply.State;
                        ChangePhase(reply.State);
                        if (vacancyChanged && same && Voting)
                        {
                            RefreshButtons();
                            Report(stateText.Text);
                        }
                    }
                }
                catch (Exception error)
                {
                    if (phase == Phase.Starting || ++failures >= 3) throw;
                    if (failures == 1) Report("暂时无法查询房间状态，将自动重试。" + error.Message);
                }
            }
            var delay = Task.Delay(phase == Phase.Ending ? 1500 : phase == Phase.Lobby || Voting || Empty ? 4000 : 9000, closing.Token);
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
                JoinRoom.CheckHostComponents();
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
                var progress = new Preparation(map != null);
                preparing = progress;
                ChangePhase(Phase.Starting);
                room.Text = id;
                Report(progress.Activity + "。存档 ID 为 " + id);
                using var ticker = new System.Windows.Forms.Timer { Interval = 500 };
                ticker.Tick += delegate {
                    if (phase == Phase.Starting && !closing.IsCancellationRequested)
                        stateText.Text = progress.Label;
                };
                ticker.Start();
                await Task.Run(() => {
                    if (map != null)
                    {
                        using (var settings = new MemoryStream(map, false)) Remote(host, "new", id, settings);
                        return;
                    }
                    using (var zip = Temporary())
                    {
                        try { Pack(zip, path); }
                        catch (FileNotFoundException) { throw; }
                        catch (IOException) { throw new IOException("无法读取或压缩存档，请检查文件占用和本机磁盘空间。"); }
                        Remote(host, "upload", id, zip);
                    }
                });
                closing.Token.ThrowIfCancellationRequested();
                RememberId(id, pending: true);
                progress.Uploaded();
                stateText.Text = progress.Label;
                Report("云端已收到开局数据。请保持窗口打开。");
                passwordScope.Bind(host, id);
                var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                launch = Task.Run(() => Remote(host, "start", id, null, ready, count, limit, pass, monitor.Token, numbered,
                    progress: progress));
                await Task.WhenAny(ready.Task, launch);
                if (!ready.Task.IsCompleted)
                {
                    await launch; // Keep preparation errors, e.g. locked map.
                    throw new IOException("未收到房间就绪通知。");
                }
                string assigned = await ready.Task;
                RememberId(id);
                if (numbered != (assigned != null))
                    throw new IOException("服务器未确认所选邀请方式，请用存档 ID 接管并检查房间状态。");
                code.Text = assigned ?? "";
                preparing = null;
                Report("开房用时 " + progress.Elapsed + "，正在等待玩家入场。");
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
            else if (last is Phase.Won or Phase.Lost)
                Report(stateText.Text + "结局不生成续玩存档。原存档和此前保存的版本均保留。");
            else if (last == Phase.Cancelled || last == Phase.Abandoned) Report(stateText.Text);
            else Report("房间已关闭，未确认末帧保存。可尝试取回上次成功保存的进度。");
        }
        catch (Exception error)
        {
            if (!restoring && phase == Phase.Starting) RestoreId();
            if (!restoring && phase == Phase.Starting && Reply.Declined(error.Message)) Report(error.Message);
            else Report((restoring || phase != Phase.Starting && phase != Phase.Idle
                ? "房间管理连接中断，请使用原 ID 重新接管或取回存档。"
                : "开房未完成。如已提交，可点击“查找本机活动房间”后接管。") + Preparation.LocalFailure(error));
        }
        finally
        {
            preparing = null;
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
        // A failed final download must not offer an earlier checkpoint
        // as this download. Publish the shortcut only after both files land.
        downloaded = null;
        try
        {
            string host = RoomTunnel.Alias(alias.Text.Trim());
            string id = room.Text;
            saving = true;
            RefreshButtons();
            Report(live ? "正在请求云端保存新进度，当前运行或暂停状态将保留。尚未执行的排队指令不会写入存档。" :
                "正在下载云端最近一次保存的进度…");
            bool unconfirmed = false;
            string folder = await Task.Run(() => {
                using (var zip = Temporary())
                {
                    unconfirmed = Remote(host, live ? "save" : "fetch", id, zip).ArchiveUnconfirmed;
                    return Unpack(zip, id);
                }
            });
            if (unconfirmed)
            {
                Report("末帧归档尚未确认。已取回的备份可能缺少最后的进度，请保留存档 ID。" +
                    "若云端仍在归档，可稍后重试。若对局异常中断，可从“云端存档”中手动选择备份。备份目录为 " + folder);
                return;
            }
            if (alias.Text.Trim() == host && room.Text == id)
                downloaded = Path.Combine(folder, "TABMP_Rec.zxsav");
            Report("已下载到 " + folder);
        }
        catch (VotePending) { OnVotePending(); }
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

    static string Command(string action, string id)
    {
        if (!ValidId(id)) throw new ArgumentException("存档 ID 须为 32 位小写十六进制字符。");
        return "bash tabmp-check/tools/cloud-host-v4411j.sh " + action + " " + id;
    }

    // Never ask for a server's current ID. Match only known native requests,
    // independently of the editable combo box, old LAN IDs and other aliases.
    static string FindKnown(string host, CancellationToken stop)
    {
        string[] ids = KnownIds(host).ToArray();
        if (ids.Length == 0) throw new IOException("当前 SSH 别名下没有本机开房记录。");
        const int batch = 32;
        for (int first = 0; first < ids.Length; first += batch)
        {
            stop.ThrowIfCancellationRequested();
            int count = Math.Min(batch, ids.Length - first);
            string command = Command("match", ids[first]);
            if (count > 1) command += " " + string.Join(" ", ids, first + 1, count - 1);
            string match = Execute(host, command, "match", null, null, null, stop, default).MatchId;
            if (match == "") continue;
            if (match == null || Array.IndexOf(ids, match, first, count) < 0)
                throw new IOException("服务器未确认本批开房记录。");
            return match;
        }
        return null;
    }

    // Verify the same open file that JoinRoom is about to use, including
    // manually selected tickets. A valid ticket can belong to a later room
    // on the same host, even when player counts and versions match.
    internal static void VerifyHostSeat(string host, string id, Stream input, int slot)
    {
        if (slot != 1) throw new InvalidDataException("请使用本局的 1 号房主席位。");
        string command = Command("verify", id);
        long position = input.Position;
        try
        {
            input.Position = 0;
            using var sha = SHA256.Create();
            command += " " + BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }
        finally { input.Position = position; }
        Execute(host, command, "verify", null, null, null, default, default);
    }

    Reply Remote(string host, string action, string id, Stream zip, TaskCompletionSource<string> ready = null,
                 int count = 0, int limit = 0, byte[] pass = null, CancellationToken stop = default, bool numbered = false,
                 string vacancy = null, Preparation progress = null)
    {
        string command = Command(action, id);
        if (action == "abandon")
        {
            if (!ValidVacancy(vacancy)) throw new ArgumentException("房间无人状态已过期，请重新确认。");
            command += " --discard-unsaved " + vacancy;
        }
        if (action == "start")
        {
            command += string.Format(CultureInfo.InvariantCulture, " {0} {1} {2} {3}", count, limit, delay, threads);
            command += (pass != null && pass.Length > 0 ? " 1 " : " 0 ") + quick.ToString(CultureInfo.InvariantCulture);
            if (numbered) command += " 1";
        }
        return Execute(host, command, action, zip, ready, pass, closing.Token, stop, progress);
    }

    static Reply Execute(string host, string command, string action, Stream zip, TaskCompletionSource<string> ready,
                         byte[] pass, CancellationToken closed, CancellationToken stop, Preparation progress = null)
    {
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
        closed.ThrowIfCancellationRequested();
        using (var child = Process.Start(info))
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed, stop))
        using (timeout.Token.Register(() => Stop(child)))
        {
            // Play time excludes pauses and ballots. Only bound preparation,
            // then rely on the SSH keepalive and explicit local cancellation.
            timeout.CancelAfter(action == "start" ? 1200000 : (action == "status" || action == "begin" || action == "verify" || action == "match") ? 30000 : 900000);
            var reply = new Reply();
            var errors = new StringBuilder();
            child.ErrorDataReceived += (sender, e) => {
                if (action == "fetch" && e.Data == "TABMP_ARCHIVE_UNCONFIRMED")
                    reply.ArchiveUnconfirmed = true;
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
                        else if (ready != null && !ready.Task.IsCompleted && e.Data.StartsWith("TABMP_PREP_", StringComparison.Ordinal))
                            progress?.Read(e.Data);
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
                if (child.ExitCode == 75 && (action == "save" || action == "finish" || action == "pause" || action == "resume"))
                    throw new VotePending();
                if (child.ExitCode == 76 && (action == "pause" || action == "resume"))
                    throw new EmptyHold();
                if (child.ExitCode == 127)
                    throw new IOException("请确认服务器已安装开房脚本 tabmp-check/tools/cloud-host-v4411j.sh。");
                if (child.ExitCode == 255) throw new IOException(RoomTunnel.Error(errors.ToString()));
                if (child.ExitCode != 0)
                {
                    throw new IOException(Reply.Failure(errors.ToString()));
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
