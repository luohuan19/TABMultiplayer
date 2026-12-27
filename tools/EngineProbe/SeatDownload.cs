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
    const int MaxTransferMs = 7 * 60_000;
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

    // The owner can be pulling a late-game save at the same time as five
    // guests. Allow a minute without growth and leave about three minutes
    // of a fresh lobby's ten-minute budget for game startup.
    internal static bool WaitForCopy(Func<int, bool> waitForExit, Func<long> elapsedMs, Func<long> received)
    {
        const int stallMs = 60_000;
        long highWater = 0, deadline = stallMs;
        while (true)
        {
            long remaining = deadline - elapsedMs();
            if (remaining <= 0) return waitForExit(0);
            if (waitForExit((int)Math.Min(1000, remaining))) return true;
            long size = received();
            if (size <= highWater) continue;
            highWater = size;
            deadline = Math.Min(MaxTransferMs, elapsedMs() + stallMs);
        }
    }

    long Received()
    {
        // scp creates the file after logging in. A missing file or a
        // temporary sharing violation does not count as progress.
        try { return new FileInfo(file).Length; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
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
            var clock = Stopwatch.StartNew();
            if (!WaitForCopy(child.WaitForExit, () => clock.ElapsedMilliseconds, Received))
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
