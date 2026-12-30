using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using TABMP.MP;

// Loaded on demand from CloudRoom/JoinRoom.exe by the regular launcher.
// The public boundary uses only framework types, never either build of the game Mod.
public sealed class CloudRoomPage : UserControl
{
    readonly Form owner;
    readonly Func<Dictionary<string, string>> preferences;
    Dictionary<string, string> settings;
    readonly JoinRoom.Window guest;
    readonly CloudHost host;
    readonly Button guestTab = new Button { Text = "加入房间", AutoSize = true };
    readonly Button hostTab = new Button { Text = "房主管理", AutoSize = true };
    readonly Label state = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Name = "status" };
    bool managing;

    public CloudRoomPage(Form owner, Func<Dictionary<string, string>> preferences, Action<Control> style)
        : this(owner, preferences, style, "") { }

    internal CloudRoomPage(Form owner, Func<Dictionary<string, string>> preferences, Action<Control> style, string game)
    {
        this.owner = owner;
        this.preferences = preferences;
        settings = preferences?.Invoke();
        NativeRecall.Embedded = settings != null;
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        Dock = DockStyle.Fill;
        Padding = new Padding(24, 16, 24, 18);
        Size = new Size(770, 744);
        var header = new FlowLayoutPanel {
            AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(0, 0, 0, 10)
        };
        header.Controls.Add(new Label {
            Name = "title", Text = "云端房间", AutoSize = true,
            Margin = new Padding(0, 4, 20, 0), Anchor = AnchorStyles.Left
        });
        header.Controls.Add(guestTab);
        header.Controls.Add(hostTab);
        state.Margin = new Padding(12, 5, 0, 0);
        header.Controls.Add(state);

        var content = new Panel { Name = "card", Dock = DockStyle.Fill };
        Controls.Add(content);
        Controls.Add(header);
        guest = new JoinRoom.Window(owner, Read("TABMP_CLOUD_GAME") ?? game, Read);
        content.Controls.Add(guest);
        if (guest.HostAllowed)
        {
            host = new CloudHost(guest, Read);
            content.Controls.Add(host);
            hostTab.Click += delegate { SelectRole(true); };
            host.Changed = UpdateState;
            guest.BusyChanged = busy => host.RefreshActions();
            // A cancelled close must not tear down the room monitor or timer.
            owner.FormClosing += host.OnClosing;
        }
        else hostTab.Visible = false;
        guestTab.Click += delegate { SelectRole(false); };
        style?.Invoke(this);
        if (settings != null)
        {
            using var graphics = owner.CreateGraphics();
            float scale = graphics.DpiX / 96f;
            if (Math.Abs(scale - 1) > 0.01f) Scale(new SizeF(scale, scale));
        }
        SelectRole(host != null && Read("TABMP_CLOUD_ROLE") == "host");
        VisibleChanged += delegate {
            if (Visible) SyncPreferences();
            UpdateState();
        };
        ResumeLayout(true);
    }

    string Read(string key) => settings == null ? Environment.GetEnvironmentVariable(key)
        : settings.TryGetValue(key, out var value) ? value : null;

    void SyncPreferences()
    {
        if (preferences == null || guest.Busy || host?.InUse == true) return;
        var previous = settings;
        settings = preferences();
        guest.RefreshProfile(previous);
        host?.RefreshProfile(previous);
    }

    void SelectRole(bool manager)
    {
        managing = manager;
        guest.Visible = !manager;
        if (host != null) host.Visible = manager;
        foreach (var tab in new[] { guestTab, hostTab })
        {
            bool selected = tab == (manager ? hostTab : guestTab);
            tab.BackColor = selected ? Color.FromArgb(232, 163, 60) : Color.FromArgb(44, 47, 54);
            tab.ForeColor = selected ? Color.FromArgb(23, 24, 28) : Color.WhiteSmoke;
        }
        UpdateState();
    }

    void UpdateState()
    {
        // Keep room management usable during the entire lifetime of the game.
        if (IsDisposed || Disposing) return;
        guest.BlockGuest(host?.InUse == true);
        state.Text = guest.Busy ? "连接中或游戏运行中" : host?.InUse == true ? "正在管理房间" : "";
        if (Visible) owner.AcceptButton = managing ? null : guest.DefaultButton;
        else if (owner.AcceptButton == guest.DefaultButton) owner.AcceptButton = null;
    }
}
