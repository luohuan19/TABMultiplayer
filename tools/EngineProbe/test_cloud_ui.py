"""Exercise the Windows host's actual archive and ID handling without a GUI."""

import hashlib
from io import BytesIO
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import cloud_archive


HERE = Path(__file__).resolve().parent
HOST = (HERE / 'CloudHost.cs').read_text(encoding='utf-8')
JOIN = (HERE / 'JoinRoom.cs').read_text(encoding='utf-8')


class CloudUITest(TestCase):
    def test_helper_errors_are_explicit_and_progress_stays_on_the_status_row(self):
        helper = (HERE / 'cloud-host.sh').read_text(encoding='utf-8')
        known = HOST[HOST.index('string[] KnownErrors'):HOST.index('internal static string Failure(')]
        self.assertEqual(set(re.findall(r"'([^'\n]+。)'", helper)), set(re.findall(r'"([^"\n]+。)"', known)))
        self.assertIn('throw new IOException(Reply.Failure(errors.ToString()))', HOST)
        self.assertIn('Wide(fields, 13, stateText);', HOST)
        self.assertIn('Wide(fields, 14, log);', HOST)
        self.assertIn('using var ticker = new System.Windows.Forms.Timer', HOST)
        self.assertIn('stateText.Text = progress.Label;', HOST)

    def test_room_switch_before_ready_keeps_last_good_id(self):
        launch = HOST[HOST.index('async void StartRoom('):HOST.index('async Task Retrieve(')]
        self.assertLess(launch.index('RememberId(id, pending: true)'), launch.index('Remote(host, "start"'))
        self.assertLess(launch.index('await ready.Task;'), launch.index('RememberId(id);'))
        self.assertIn('alias.TextChanged += DownloadContextChanged;', HOST)
        self.assertIn('if (sender == alias) RestoreId();', HOST)
        self.assertIn('if (!restoring && phase == Phase.Starting) RestoreId();', launch)
        self.assertIn('await Retrieve(false);', launch)
        self.assertIn('Remote(host, live ? "save" : "fetch", id, zip)', HOST)
        self.assertIn('find.Click += FindRoom;', HOST)
        lookup = HOST[HOST.index('async void FindRoom('):HOST.index('int Choice(')]
        self.assertIn('room.SelectedItem = id;', lookup)
        self.assertNotIn('StartRoom(', lookup)
        self.assertIn('pause.Enabled = Active && !Empty && available;', HOST)
        self.assertIn('finish.Enabled = save.Enabled = Active && available;', HOST)

    def test_quick_selection_tracks_only_the_current_download(self):
        self.assertIn('room.TextChanged += DownloadContextChanged;', HOST)
        self.assertIn('latest.Click += delegate { SelectDownloaded(); };', HOST)
        self.assertIn('latest.Enabled = idle && downloaded != null;', HOST)
        reset = HOST[HOST.index('void DownloadContextChanged('):HOST.index('void SelectDownloaded(')]
        self.assertLess(reset.index('downloaded = null;'), reset.index('RefreshButtons();'))
        retrieve = HOST[HOST.index('async Task Retrieve('):HOST.index('static FileStream Temporary(')]
        self.assertLess(retrieve.index('downloaded = null;'), retrieve.index('RoomTunnel.Alias('))
        self.assertLess(retrieve.index('return Unpack(zip, id);'), retrieve.index('downloaded = Path.Combine('))
        self.assertIn('if (alias.Text.Trim() == host && room.Text == id)', retrieve)

    def test_host_bound_to_first_seat_before_game_launch(self):
        run = JOIN[JOIN.index('static int Run('):JOIN.index('static class DisplayChoices')]
        self.assertLess(run.index('if (request.Rejoin) return Return('), run.index('SeatDownload.Fetch('))
        self.assertLess(run.index('ReadSeat(archive)'), run.index('CloudHost.VerifyHostSeat('))
        self.assertLess(run.index('CloudHost.VerifyHostSeat('), run.index('RoomProbe.Check('))
        self.assertIn('alias.ReadOnly = true;', JOIN)
        self.assertIn('slot.Maximum = 1;', JOIN)

    def test_cloud_page_reuses_one_manager_and_one_game_launch(self):
        page = (HERE / 'CloudRoomPage.cs').read_text(encoding='utf-8')
        launcher = (HERE.parents[1] / 'mod/TABMP.LS2.Launcher/TABMP.Launcher/MainForm.cs').read_text()
        self.assertIn('("cloud", Txt.CloudRoom)', launcher)
        self.assertIn('if (_cloudPage != null) return;', launcher)
        self.assertIn('if (preferences == null || guest.Busy || host?.InUse == true) return;', page)
        self.assertIn('owner.FormClosing += host.OnClosing;', page)
        self.assertIn('guest.BlockGuest(host?.InUse == true);', page)
        self.assertNotIn('window.ShowDialog(', JOIN)
        self.assertNotIn('Application.ExecutablePath', HOST)
        self.assertIn('new CloudHost(guest, Read)', page)
        self.assertIn('typeof(RoomInvite).Assembly.Location', (HERE / 'RoomInvite.cs').read_text())
        self.assertIn('typeof(JoinRoom).Assembly.Location', JOIN)
        self.assertIn('if (!begin.Enabled || !OpenLobby || !hostTaken || !byNumber.Checked || controlling) return;', HOST)
        self.assertIn('Remote(host, "begin", id, null)', HOST)
        self.assertIn('case "TABMP_STARTING": BeginAccepted = true; return;', HOST)
        self.assertIn('action == "released" && seat.Slot != 1', JOIN)

    def test_extra_routes_require_a_verified_seat(self):
        run = JOIN[JOIN.index('static int Run('):JOIN.index('static class DisplayChoices')]
        self.assertIn('bool download = invite == null && string.IsNullOrEmpty(zip);', run)
        guard = run.index('seat.Gateway.Edge != null && invite == null && !download && string.IsNullOrEmpty(host)')
        for step in ('SeatDownload.Fetch(', 'CloudHost.VerifyHostSeat(', 'invite?.Verify('):
            self.assertLess(run.index(step), guard)
        route = run[guard:run.index('route = RoomProbe.Check(')]
        # The launcher must also replace the raw data used by the game
        # and its return record. Removing just the preflight route is unsafe.
        self.assertIn('seat.PublicTicket = seat.Gateway.DirectTicket();', route)
        self.assertIn('seat.Gateway = PublicRoom.Parse(seat.PublicTicket);', route)
        self.assertIn('request.Address = seat.Gateway.Address;', route)
        self.assertIn('验证线路为" + route', run)

    def test_origin_preference_stays_on_the_game_transport(self):
        # Both a fresh claim and a return preflight use the exact same
        # preference as the launched game. Keep the invite / download route.
        self.assertEqual(JOIN.count('originFirst: request.OriginFirst'), 2)
        self.assertIn('OriginFirst = Public && originFirst.Checked', JOIN)
        self.assertIn('OriginFirst = originFirst.Checked', JOIN)
        self.assertIn('new RoomInvite(request.Room, request.Password, request.Client)', JOIN)
        self.assertIn('request.Public && seat.Gateway?.Edge != null && request.OriginFirst', JOIN)
        variable = 'info.EnvironmentVariables["TABMP_SEAT_ORIGIN_FIRST"] = preferOrigin ? "1" : "0";'
        self.assertLess(JOIN.index('RoomTunnel.CleanEnvironment(info);'), JOIN.index(variable))
        self.assertLess(JOIN.index(variable), JOIN.index('Process.Start(info)'))
        self.assertIn('if (!string.IsNullOrEmpty(hostRoom)) originFirst.Checked = DisplayChoices.HostOriginFirst();', JOIN)
        self.assertEqual(JOIN.count('originFirst.Checked = '), 1)
        game = (HERE / 'SeatConnection.cs').read_text()
        self.assertIn('originFirst: native && Environment.GetEnvironmentVariable("TABMP_SEAT_ORIGIN_FIRST") == "1"', game)

    def test_attachment_clears_unrelated_invites_but_allows_same_room_return(self):
        launch = HOST[HOST.index('async void StartRoom('):HOST.index('async Task Retrieve(')]
        self.assertLess(launch.index('passwordScope.Bind(host, id);'), launch.index('Remote(host, "start"'))
        self.assertIn('if (attached && (OpenLobby || Active || Voting)) passwordScope.Bind(alias.Text.Trim(), room.Text);', HOST)
        monitor = HOST[HOST.index('async Task<Phase> MonitorRoom('):HOST.index('async void StartRoom(')]
        self.assertLess(monitor.index('if (!passwordScope.Matches(host, id)) password.Clear();'),
                        monitor.index('ChangePhase(reply.State);'))
        self.assertIn('!reply.HostTaken && JoinRoom.CanRecover(id)', monitor)
        self.assertIn('if (returning && !JoinRoom.CanRecover(room.Text))', HOST)
        self.assertIn('Ssh = returning ? null : host, Password = returning ? null : secret', JOIN)

    def test_recall_only_lobby_disables_fresh_admissions_and_preserves_cancel(self):
        self.assertIn('recallOnly = reply.HostRecall;', HOST)
        self.assertIn('if (next != Phase.Lobby) recallOnly = false;', HOST)
        self.assertIn('copyInvite.Enabled = numbered && (OpenLobby || Active || phase == Phase.Voting)', HOST)
        self.assertIn('export.Enabled = !numbered && OpenLobby', HOST)
        self.assertIn('OpenLobby && !hostTaken && !controlling', HOST)
        self.assertIn('cancel.Enabled = phase == Phase.Lobby && available;', HOST)
        self.assertIn('Report(recallOnly ? stateText.Text', HOST)

    def test_finish_failure_tracks_only_valid_polls_for_one_attachment(self):
        monitor = HOST[HOST.index('async Task<Phase> MonitorRoom('):HOST.index('async void StartRoom(')]
        # A new attachment (including a different room ID) starts clean. A
        # dropped SSH monitor or a retry in this loop preserves the last flag.
        self.assertLess(monitor.index('bool previouslyFailed = false;'), monitor.index('while ('))
        self.assertEqual(monitor.count('previouslyFailed'), 2)
        observe = monitor.index('ReportFinishFailure(reply, ref previouslyFailed);')
        self.assertLess(monitor.index('if (!controlling && version == commandVersion)'), observe)
        self.assertLess(monitor.index('return reply.State;'), observe)
        self.assertLess(monitor.index('Report("已接管本局的房主控制。");'), observe)
        self.assertLess(observe, monitor.index('ChangePhase(reply.State);'))
        self.assertNotIn('最后一帧未保存', HOST[HOST.index('void ChangePhase('):HOST.index('sealed class VotePending')])

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_windows_server_archive_round_trip(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            (root / 'Program.cs').write_text(program(root), encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)
            check_uploads(root)


def program(root):
    # Build two real server replies for one room, then have the host save
    # them both and send them back to the real Python importer.
    for name in ('first', 'second'):
        pair = root / name
        pair.mkdir()
        (pair / 'session.zxsav').write_bytes(name.encode())
        (pair / 'session.zxcheck').write_bytes(b'check-' + name.encode())
        with (root / (name + '.zip')).open('wb') as out:
            cloud_archive.send(pair, out)
    tunnel = (HERE / 'RoomTunnel.cs').read_text(encoding='utf-8')
    alias = tunnel[tunnel.index('internal static string Alias('):tunnel.index('internal static string OpenSsh(')]
    ids = HOST[HOST.index('string Setting('):HOST.index('void RestoreId()')]
    settings = HOST[HOST.index('int Choice('):HOST.index('void SelectSave(')]
    methods = HOST[HOST.index('async Task Retrieve('):HOST.index('Reply Remote(')]
    status = (HOST[HOST.index('string downloaded;'):HOST.index('    int commandVersion;')] +
              HOST[HOST.index('bool Empty =>'):HOST.index('internal CloudHost(')] +
              HOST[HOST.index('sealed class Reply'):HOST.index('void ChangePhase(')] +
              HOST[HOST.index('sealed class VotePending'):HOST.index('void OnVotePending(')] +
              HOST[HOST.index('static bool ValidVacancy'):HOST.index('async void AbandonRoom')])
    local = 'Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)'
    docs = 'Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)'
    assert ids.count(local) == 1 and methods.count(docs) == 1
    constants = HOST[HOST.index('const int MiB ='):HOST.index('readonly JoinRoom.Window guest;')]
    return (HARNESS.replace('/* alias */', alias)
            .replace('/* methods */', constants + status + ids.replace(local, 'Root') + settings + methods.replace(docs, 'Root'))
            .replace('/* hash */', hashlib.sha256(b'host seat').hexdigest())
            .replace('/* path */', str(root).replace('"', '""')))


def check_uploads(root):
    for name in ('first', 'second', 'original'):
        pair = root / ('received-' + name)
        cloud_archive.upload(pair, BytesIO((root / ('send-' + name)).read_bytes()))
        expected_slot = '我的 基地' if name == 'original' else 'TABMP_Rec'
        assert (pair / 'slot.txt').read_bytes() == expected_slot.encode()
        assert (pair / 'session.zxsav').read_bytes() == name.encode()
        assert (pair / 'session.zxcheck').read_bytes() == b'check-' + name.encode()
    settings = cloud_archive.validate_settings((root / 'settings.txt').read_bytes())
    assert settings == dict(name='共享 基地', seed='-2147483648', theme='6', population='5',
                            duration='3', scale='8', spread='2', types='1', extras='1', quick='2')


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

class RoomTunnel { /* alias */ }
namespace TABMP.MP {
    class RoomProbe { public static bool ValidLimit(int n) => n == 0 || n >= 240 && n <= 100000; }
    class NativeRecall { public static bool Enabled = true; }
}
class Program {
    const string Root = @"/* path */";
    readonly Func<string, string> read = Environment.GetEnvironmentVariable;
    /* methods */

    // Keep the real Retrieve and SelectDownloaded paths, including the
    // failed automatic fetch after an earlier successful live download.
    class Field { public string Text; }
    readonly Field alias = new(), room = new();
    string selected, replyFile, report;
    bool unconfirmed;
    bool restored;
    void RestoreId() => restored = true;
    void RefreshButtons() { }
    void Report(string message) => report = message;
    void OnVotePending() => throw new Exception("Unexpected ballot");
    void SelectSave(string path) => selected = path;
    Reply Remote(string host, string action, string id, Stream zip) {
        Check(host == "mc" && id == room.Text && saving && downloaded == null);
        if (replyFile == null) throw new IOException("Interrupted download");
        Check(action == (replyFile == "first" ? "save" : "fetch"));
        using var input = File.OpenRead(Path.Combine(Root, replyFile + ".zip"));
        input.CopyTo(zip);
        return new Reply { ArchiveUnconfirmed = unconfirmed };
    }

    static string command;
    static Func<string[], string> answer;
    static Reply Execute(string host, string cmd, string action, Stream zip, TaskCompletionSource<string> ready,
                        byte[] pass, CancellationToken close, CancellationToken stop) {
        var response = new Reply();
        if (action == "match") {
            string[] candidates = cmd.Split(' ').Skip(3).ToArray();
            Check(cmd.Split(' ')[2] == "match" && candidates.Length >= 1 && candidates.Length <= 32);
            Check(candidates.All(ValidId) && ready == null && zip == null && pass == null);
            response.Read(answer(candidates));
            return response;
        }
        Check(host == "mc" && action == "verify" && pass == null && zip == null);
        command = cmd;
        return response;
    }

    static void Check(bool yes) { if (!yes) throw new Exception("Cloud UI invariant failed"); }
    static void Reject<T>(Action operation) where T: Exception {
        try { operation(); throw new Exception("Expected " + typeof(T).Name); }
        catch (T) { }
    }

    static void Send(string save, string name) {
        using var zip = Temporary();
        Pack(zip, save);
        Check(zip.Position == 0);
        using var output = File.Create(Path.Combine(Root, "send-" + name));
        zip.CopyTo(output);
    }

    static void Main() {
        foreach (bool fresh in new[]{true, false}) {
            var prep = new Preparation(fresh);
            Check(prep.Activity == (fresh ? "正在提交地图设置" : "正在校验并上传本地存档"));
            prep.Uploaded();
            Check(prep.Activity == "正在等待云端房间就绪"); // Older hosts may only send READY.
            foreach (string unsafeLine in new[]{"TABMP_PREP_WORLD /private/path", "TABMP_PREP_ENGINE ",
                    " TABMP_PREP_RUNTIME", "TABMP_PREP_SEATS\n", "TABMP_PREP_OTHER", "TABMP_READY"}) {
                prep.Read(unsafeLine);
                Check(prep.Activity == "正在等待云端房间就绪");
            }
            prep.Read("TABMP_PREP_RUNTIME");
            Check(prep.Activity == "正在准备云端运行环境");
            prep.Read("TABMP_PREP_WORLD");
            Check(prep.Activity == (fresh ? "正在生成生存地图" : "正在载入开局存档"));
            prep.Read("TABMP_PREP_ENGINE");
            prep.Read("TABMP_PREP_RUNTIME");
            Check(prep.Activity == "正在启动云端游戏引擎");
            prep.Read("TABMP_PREP_SEATS");
            Check(prep.Label.StartsWith("正在准备玩家席位和连接入口…  已用 "));
        }
        Check(Preparation.Duration(TimeSpan.FromSeconds(59)) == "59 秒");
        Check(Preparation.Duration(TimeSpan.FromSeconds(63)) == "1 分 03 秒");
        Check(Preparation.Duration(TimeSpan.FromSeconds(3602)) == "60 分 02 秒");
        var monitor = new Program();
        string lastEdge = null;
        foreach (var path in new[]{"PUBLIC", "RECONNECTING", "NETBIRD", "DIRECT", "PUBLIC"})
        {
            var status = new Reply();
            status.Read("TABMP_RUNNING");
            status.Read("TABMP_EDGE_" + path + " private");
            Check(status.EdgeStatus == null);
            status.Read("TABMP_EDGE_" + path);
            Check(status.State == Phase.Playing && status.EdgeStatus.Contains("分发机"));
            monitor.ReportEdge(status, ref lastEdge);
            Check(monitor.report == status.EdgeStatus && lastEdge == monitor.report);
            monitor.report = null;
            monitor.ReportEdge(new Reply(), ref lastEdge);
            monitor.ReportEdge(status, ref lastEdge);
            Check(monitor.report == null);
        }
        const string known = "云端生成地图或读取存档失败，请核对设置与存档。";
        Check(Reply.Failure("private\n" + known + "\r\n") == known);
        const string busy = "本次未开房。服务器已有房间。若是你开的，请点“查找本机活动房间”，再点“接管已有房间”。";
        Check(Reply.Declined(Reply.Failure("private\n" + busy + "\r\n")));
        Check(!Reply.Declined(known) && !Reply.Declined(busy + "private"));
        foreach (string unknown in new[]{known + " 额外文本。", "登录密码。", "secret", "unknown\n/home/probe/"})
            Check(Reply.Failure(unknown) == Reply.Failure(""));
        Check(!Preparation.LocalFailure(new FileNotFoundException("missing private", "private")).Contains("private"));
        Check(!Preparation.LocalFailure(new UnauthorizedAccessException("private")).Contains("private"));
        string good = new string('a', 32), waiting = new string('b', 32);
        foreach (bool generated in new[]{false, true}) {
            var scope = new PasswordScope { Generated = generated };
            Check(!scope.Matches("mc", good)); // fresh default, typed or generated
            scope.Bind("mc", good);
            Check(scope.Matches("mc", good) && scope.Generated == generated);
            Check(!scope.Matches("other", good) && !scope.Matches("mc", waiting));
            scope = default;
            Check(!scope.Matches("mc", good));
        }
        var lobby = new Program { phase = Phase.Lobby };
        Check(!lobby.CanReturn);
        lobby.lobbyReturn = true;
        Check(lobby.CanReturn && !lobby.Active);
        lobby.hostTaken = true;
        Check(!lobby.CanReturn);
        lobby.hostTaken = false;
        var recall = new Reply();
        recall.Read("TABMP_LOBBY");
        Check(!recall.HostRecall && lobby.OpenLobby);
        recall.Read("TABMP_HOST_RECALL");
        Check(recall.State == Phase.Lobby && recall.HostRecall && !recall.HostTaken);
        lobby.recallOnly = recall.HostRecall;
        Check(lobby.CanReturn && !lobby.OpenLobby && !lobby.Active);
        lobby.lobbyReturn = false;
        Check(!lobby.CanReturn && !lobby.OpenLobby);
        recall.Read("TABMP_RUNNING");
        recall.Read("TABMP_HOST_RECALL");
        Check(!recall.HostRecall && recall.State == Phase.Playing);
        lobby.lobbyReturn = true;
        lobby.phase = Phase.Ending;
        Check(!lobby.CanReturn);
        lobby.phase = Phase.Idle;
        Check(!lobby.CanReturn);
        string legacy = IdPath("mc", false, legacy: true);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy));
        File.WriteAllText(legacy, new string('d', 32));
        StoreId("mc", good, false);
        StoreId("mc", good, true);
        StoreId("mc", waiting, true);
        Check(ReadId(IdPath("mc", false)) == good && ReadId(IdPath("mc", true)) == waiting);
        Check(ReadId(IdPath("second", false)) == null);
        Reject<ArgumentException>(() => IdPath("../mc", false));
        StoreId("mc", waiting, false);
        Check(ReadId(IdPath("mc", false)) == waiting);
        Check(ReadId(legacy) == new string('d', 32));
        File.WriteAllText(IdPath("mc", false), new string('X', 32));
        Check(ReadId(IdPath("mc", false)) == null);

        // Older v4 pointers are migrated. Two starts in a row cannot hide
        // the previous launch even if its SSH window closed before readiness.
        string lost = new string('c', 32);
        File.WriteAllText(IdPath("mc", true), lost);
        StoreId("mc", good, true);
        StoreId("mc", waiting, true);
        File.WriteAllText(Path.Combine(RequestDir("mc"), new string('e', 32) + ".txt"), good);
        StoreId("other", new string('f', 32), true);
        Check(KnownIds("mc").OrderBy(s => s).SequenceEqual(new[]{good, waiting, lost}));
        Reject<ArgumentException>(() => StoreId("mc", "../id", true));
        Reject<IOException>(() => FindKnown("unused", default));
        answer = ids => ids.Contains(lost) ? "TABMP_MATCH " + lost : "TABMP_NO_MATCH";
        Check(FindKnown("mc", default) == lost);
        Check(FindKnown("other", default) == null);
        foreach (string invalid in new[]{"", "TABMP_MATCH " + new string('d', 32),
                 "TABMP_MATCH " + lost + " other", "TABMP_RUNNING"}) {
            answer = ids => invalid;
            Reject<IOException>(() => FindKnown("mc", default));
        }
        for (int i = 1; i <= 40; i++) StoreId("batch", i.ToString("x32"), true);
        string last = KnownIds("batch").Last();
        answer = ids => "TABMP_MATCH " + last;
        Reject<IOException>(() => FindKnown("batch", default));
        answer = ids => ids.Contains(last) ? "TABMP_MATCH " + last : "TABMP_NO_MATCH";
        Check(FindKnown("batch", default) == last);

        foreach (string initial in new[]{"TABMP_RUNNING", "TABMP_PAUSED"}) {
            var reply = new Reply();
            reply.Read(initial);
            reply.Read("TABMP_OPTIONS 5 0");
            reply.Read("TABMP_EMPTY");
            Check(reply.Count == 5 && reply.State == (initial == "TABMP_PAUSED" ? Phase.EmptyPaused : Phase.Empty));
            var ui = new Program { phase = reply.State };
            Check(ui.Empty && ui.Active && ui.CanReturn && !ui.Voting && !ui.CanAbandon);
            reply.Read("TABMP_VOTING");
            reply.Read("TABMP_EMPTY");
            ui.phase = reply.State;
            Check(ui.Voting && !ui.Active && !ui.Empty && ui.CanReturn);
            reply.Read("TABMP_ENDING");
            reply.Read("TABMP_EMPTY");
            Check(reply.State == Phase.Ending);
        }

        foreach (Phase state in new[]{Phase.Empty, Phase.EmptyPaused}) {
            var ui = new Program { phase = state };
            var failed = new Reply { State = state };
            failed.Read("TABMP_FINISH_FAILED");
            bool prior = false;
            ui.ReportFinishFailure(failed, ref prior);
            Check(prior && ui.report.Contains("自动重试") && ui.phase == state);
            ui.report = null;
            ui.ReportFinishFailure(failed, ref prior);
            Check(ui.report == null); // no new warning for the same failed close
            ui.ReportFinishFailure(new Reply { State = state }, ref prior);
            Check(!prior && ui.report == null);
            ui.ReportFinishFailure(failed, ref prior);
            Check(prior && ui.report.Contains("自动重试"));

            // A manual retry can clear and set the flag between two polls.
            ui.phase = Phase.Ending;
            ui.ReportFinishFailure(failed, ref prior);
            Check(ui.report.StartsWith("最后一帧未保存"));
            ui.phase = state;
            ui.report = null;
            ui.ReportFinishFailure(failed, ref prior);
            Check(ui.report == null);
            ui.phase = Phase.Starting;
            bool reattached = false;
            ui.ReportFinishFailure(failed, ref reattached);
            Check(reattached && ui.report.Contains("自动重试"));
        }

        using var input = new MemoryStream(Encoding.UTF8.GetBytes("host seat"));
        input.Position = 3;
        Reject<InvalidDataException>(() => VerifyHostSeat("mc", good, input, 2));
        Reject<ArgumentException>(() => VerifyHostSeat("mc", "bad", input, 1));
        Check(command == null);
        VerifyHostSeat("mc", good, input, 1);
        Check(command.EndsWith(" verify " + good + " /* hash */") && input.Position == 3);

        foreach (string field in new[] {"name=共享 基地", "seed=-2147483648", "theme=6", "duration=3",
                   "population=5", "scale=8", "spread=2", "types=1", "extras=1", "quick=2"}) {
            string[] pair = field.Split('=');
            Environment.SetEnvironmentVariable("TABMP_CLOUD_" + pair[0].ToUpperInvariant(), pair[1]);
        }
        File.WriteAllBytes(Path.Combine(Root, "settings.txt"), monitor.NewMap());
        Environment.SetEnvironmentVariable("TABMP_CLOUD_SEED", "-2147483649");
        Reject<ArgumentException>(() => monitor.NewMap());

        string source = Path.Combine(Root, "我的 基地.zxsav");
        File.WriteAllText(source, "original");
        Reject<FileNotFoundException>(() => Send(source, "missing"));
        File.WriteAllText(Path.ChangeExtension(source, ".zxcheck"), "check-original");
        Send(source, "original");
        string previous = null;
        var downloads = new Program();
        downloads.alias.Text = "mc";
        downloads.room.Text = good;
        foreach (string name in new[] {"first", "second"}) {
            downloads.replyFile = name;
            downloads.Retrieve(name == "first").GetAwaiter().GetResult();
            downloads.SelectDownloaded();
            Check(downloads.selected != null && downloads.selected == downloads.downloaded && !downloads.saving);
            string folder = Path.GetDirectoryName(downloads.selected);
            Check(folder != previous);
            if (previous != null) Check(File.ReadAllText(Path.Combine(previous, "TABMP_Rec.zxsav")) == "first");
            Send(downloads.selected, name);
            previous = folder;
            downloads.selected = null;
            downloads.replyFile = null;
            downloads.Retrieve(false).GetAwaiter().GetResult();
            downloads.SelectDownloaded();
            Check(downloads.downloaded == null && downloads.selected == null && !downloads.saving);
            Check(File.ReadAllText(Path.Combine(folder, "TABMP_Rec.zxsav")) == name);
            Check(File.ReadAllText(Path.Combine(folder, "TABMP_Rec.zxcheck")) == "check-" + name);
        }
        string copy = Path.Combine(previous, "TABMP_Rec.zxsav");
        foreach (var field in new[]{downloads.room, downloads.alias}) {
            downloads.downloaded = copy;
            downloads.DownloadContextChanged(field, EventArgs.Empty);
            downloads.SelectDownloaded();
            Check(downloads.downloaded == null && downloads.selected == null);
            Check(downloads.restored == (field == downloads.alias) && File.Exists(copy));
        }
        string cloud = Path.Combine(Root, "TABMP", "CloudSaves");
        Check(Directory.GetDirectories(cloud).Length == 2);
        downloads.unconfirmed = true;
        downloads.replyFile = "second";
        downloads.Retrieve(false).GetAwaiter().GetResult();
        downloads.SelectDownloaded();
        Check(downloads.downloaded == null && downloads.selected == null && !downloads.saving);
        Check(downloads.report.Contains("末帧归档尚未确认"));
        var fallback = Directory.GetDirectories(cloud).Single(path => downloads.report.EndsWith(path));
        Check(Directory.GetDirectories(cloud).Length == 3 && fallback != previous);
        Check(File.ReadAllText(Path.Combine(fallback, "TABMP_Rec.zxsav")) == "second");
        Check(File.ReadAllText(Path.Combine(fallback, "TABMP_Rec.zxcheck")) == "check-second");
        downloads.downloaded = source;
        File.Move(Path.ChangeExtension(source, ".zxcheck"), Path.Combine(Root, "relocated.zxcheck"));
        downloads.SelectDownloaded();
        Check(downloads.downloaded == null && downloads.selected == null);
        Check(File.ReadAllText(source) == "original");
        using var broken = new MemoryStream();
        using (var zip = new ZipArchive(broken, ZipArchiveMode.Create, true)) {
            zip.CreateEntry("TABMP_Rec.zxsav");
            zip.CreateEntry("../TABMP_Rec.zxcheck");
        }
        Reject<InvalidDataException>(() => Unpack(broken, good));
        Check(Directory.GetDirectories(cloud).Length == 3);
    }
}
'''
