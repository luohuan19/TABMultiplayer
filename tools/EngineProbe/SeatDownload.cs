using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

// Only the SSH account owner can fetch a ticket this way. Other players
// receive their own ZIP privately and do not need access to the SSH host.
internal sealed class SeatDownload : IDisposable
{
    readonly string directory, file;

    SeatDownload()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) throw new IOException("找不到本地应用数据目录。");
        directory = Path.Combine(local, "TABMP", "tickets", Guid.NewGuid().ToString("N"));
        file = Path.Combine(directory, "seat.zip");
        Directory.CreateDirectory(directory);
    }

    internal static IDisposable Fetch(string alias, int slot, out string zip)
    {
        RoomTunnel.Alias(alias);
        if (slot < 1 || slot > 6) throw new ArgumentOutOfRangeException(nameof(slot));
        string scp = RoomTunnel.OpenSsh("scp.exe");
        var download = new SeatDownload();
        try
        {
            download.Copy(scp, alias, slot);
            zip = download.file;
            return download;
        }
        catch
        {
            download.Dispose();
            throw;
        }
    }

    void Copy(string scp, string alias, int slot)
    {
        string remote = alias + ":tabmp-check/current/seat-" + slot.ToString(CultureInfo.InvariantCulture) + ".zip";
        var info = new ProcessStartInfo {
            FileName = scp, WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, Arguments = RoomTunnel.Options + " -B " + remote + " seat.zip"
        };
        RoomTunnel.CleanEnvironment(info);
        var errors = new StringBuilder();
        int stderrClosed = 0;
        using (var child = Process.Start(info))
        {
            child.ErrorDataReceived += (sender, args) => {
                if (args.Data == null) { Interlocked.Exchange(ref stderrClosed, 1); return; }
                lock (errors)
                    if (errors.Length < 8192) errors.AppendLine(args.Data);
            };
            child.BeginErrorReadLine();
            if (!child.WaitForExit(60000))
            {
                try { child.Kill(); }
                catch (InvalidOperationException) { }
                child.WaitForExit(3000);
                throw new TimeoutException("下载席位超时。请检查网络后重试，或手动选择席位包。");
            }
            if (child.ExitCode != 0 || !File.Exists(file))
            {
                SpinWait.SpinUntil(() => Volatile.Read(ref stderrClosed) == 1, 300);
                string message;
                lock (errors) message = errors.ToString();
                if (message.IndexOf("No such file", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new IOException("当前房间没有这个席位。请确认房主已看到房间就绪，并核对席位号。");
                throw new IOException("下载席位失败。" + RoomTunnel.Error(message));
            }
        }
    }

    public void Dispose()
    {
        try
        {
            File.Delete(file);
            Directory.Delete(directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
