using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// The host alias always comes from the player. A seat supplies only the numeric
// destination port on the SSH server's loopback interface.
internal sealed class RoomTunnel : IDisposable
{
    internal const string Options =
        "-o BatchMode=yes -o StrictHostKeyChecking=yes -o UpdateHostKeys=no -o ConnectTimeout=8 -o ConnectionAttempts=1 " +
        "-o ControlMaster=no -o ControlPath=none -o ControlPersist=no " +
        "-o IgnoreUnknown=ForkAfterAuthentication -o ForkAfterAuthentication=no " +
        "-o ServerAliveInterval=15 -o ServerAliveCountMax=3 -o ExitOnForwardFailure=yes " +
        "-o GatewayPorts=no -o ForwardAgent=no -o ForwardX11=no -o PermitLocalCommand=no";

    internal static void CleanEnvironment(ProcessStartInfo info)
    {
        foreach (string key in new System.Collections.ArrayList(info.EnvironmentVariables.Keys))
            if (key.StartsWith("TABMP_", StringComparison.OrdinalIgnoreCase))
                info.EnvironmentVariables.Remove(key);
    }

    internal static string Alias(string text)
    {
        if (text == null || !Regex.IsMatch(text, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,62}\z"))
            throw new ArgumentException("SSH 别名须以英文字母或数字开头，最多 63 个字符，可包含点、短横线和下划线。");
        return text;
    }

    internal static string OpenSsh(string file)
    {
        if (file != "ssh.exe" && file != "scp.exe") throw new ArgumentException("不支持的 OpenSSH 工具。");
        string path = Path.Combine(Environment.SystemDirectory, "OpenSSH", file);
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到 Windows OpenSSH 客户端。请安装该可选功能，或使用手动隧道和已有席位包。");
        return path;
    }

    // Do not display raw SSH diagnostics, which can contain private account details.
    internal static string Error(string stderr)
    {
        string s = (stderr ?? "").ToLowerInvariant();
        if (s.Contains("host key") || s.Contains("identification has changed") || s.Contains("strict checking"))
            return "SSH 主机身份未经确认或已变化。请先向管理员核对主机指纹，再使用自己的 SSH 客户端确认。";
        if (s.Contains("permission denied") || s.Contains("authentication") || s.Contains("identity file"))
            return "SSH 登录失败。请确认此别名使用你获准登录的账户，并已配置可免交互使用的密钥。";
        if (s.Contains("resolve hostname") || s.Contains("not known"))
            return "找不到 SSH 主机。请检查本机 SSH 配置中的别名。";
        if (s.Contains("administratively prohibited"))
            return "SSH 服务端禁止端口转发。请使用已获准转发的账户。";
        if (s.Contains("cannot listen") || s.Contains("address already in use") || s.Contains("could not request local forwarding"))
            return "无法绑定本机转发端口。请重试以重新分配端口。";
        if (s.Contains("timed out") || s.Contains("timeout")) return "SSH 连接超时，请检查网络和服务器地址。";
        if (s.Contains("refused")) return "连接被拒绝，请确认 SSH 服务和测试房间仍在运行。";
        return "SSH 连接失败。请检查主机别名、免交互登录权限和网络。";
    }

    internal int Port { get; private set; }
    Process ssh;
    volatile bool stderrClosed;
    readonly StringBuilder diagnostics = new StringBuilder();

    internal static RoomTunnel Start(string alias, int remotePort)
    {
        var tunnel = new RoomTunnel();
        try
        {
            tunnel.Open(Alias(alias), remotePort);
            return tunnel;
        }
        catch
        {
            tunnel.Dispose();
            throw;
        }
    }

    void Open(string alias, int remotePort)
    {
        if (remotePort < 1 || remotePort > 65535) throw new ArgumentOutOfRangeException(nameof(remotePort));
        var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally { listener.Stop(); }
        var info = new ProcessStartInfo {
            FileName = OpenSsh("ssh.exe"), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true,
            Arguments = Options + string.Format(CultureInfo.InvariantCulture,
                " -N -T -n -L 127.0.0.1:{0}:127.0.0.1:{1} {2}", Port, remotePort, alias)
        };
        CleanEnvironment(info);
        ssh = Process.Start(info);
        AppDomain.CurrentDomain.ProcessExit += OnExit;
        ssh.ErrorDataReceived += (sender, args) => {
            if (args.Data == null) { stderrClosed = true; return; }
            lock (diagnostics)
                if (diagnostics.Length < 8192) diagnostics.AppendLine(args.Data);
        };
        ssh.BeginErrorReadLine();
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 15000)
        {
            if (ssh.WaitForExit(100))
            {
                SpinWait.SpinUntil(() => stderrClosed, 300);
                throw new IOException(Failure());
            }
            if (OwnsListener(ssh.Id, Port)) return;
        }
        throw new TimeoutException("等待 SSH 转发启动超时。请检查免交互登录和端口转发权限。");
    }

    internal string Failure()
    {
        lock (diagnostics)
        {
            string text = diagnostics.ToString();
            if (ssh == null || ssh.HasExited || text.IndexOf("open failed", StringComparison.OrdinalIgnoreCase) >= 0)
                return Error(text);
            return null;
        }
    }

    // Check the owner after releasing the ephemeral port. A test TCP connection
    // here would take up one of the room's limited handshake slots.
    [DllImport("iphlpapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetExtendedTcpTable(IntPtr table, ref int bytes, bool sort, int family, int kind, int reserved);

    static bool OwnsListener(int pid, int port)
    {
        const int ipv4 = 2, ownerPidListener = 3, rowBytes = 24, insufficientBuffer = 122;
        int bytes = 0;
        if (GetExtendedTcpTable(IntPtr.Zero, ref bytes, false, ipv4, ownerPidListener, 0) != insufficientBuffer || bytes < 4)
            throw new IOException("无法确认本机 SSH 端口归属。请改用手动隧道。");
        IntPtr table = Marshal.AllocHGlobal(bytes);
        try
        {
            if (GetExtendedTcpTable(table, ref bytes, false, ipv4, ownerPidListener, 0) != 0) return false;
            int count = Marshal.ReadInt32(table);
            for (int i = 0; i < count; i++)
            {
                int row = 4 + i * rowBytes; // MIB_TCPROW_OWNER_PID, six DWORDs
                if (Marshal.ReadInt32(table, row + 20) == pid &&
                    Marshal.ReadInt32(table, row + 4) == 0x0100007f &&
                    (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(table, row + 8)) == port) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(table); }
    }

    void OnExit(object sender, EventArgs args) { Dispose(); }

    public void Dispose()
    {
        AppDomain.CurrentDomain.ProcessExit -= OnExit;
        using (var owned = Interlocked.Exchange(ref ssh, null))
        {
            if (owned == null) return;
            try
            {
                if (!owned.HasExited) owned.Kill();
                owned.WaitForExit(3000);
            }
            catch (InvalidOperationException) { } // Already gone.
        }
    }
}
