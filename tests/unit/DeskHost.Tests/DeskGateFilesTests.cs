using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Xunit;

namespace Matgate.DeskHost.Tests;

// What a session may do with the clipboard, the sound and the Downloads folder of a desk host (DeskGate, DeskFiles, DeskPolicy).
public sealed class DeskGateFilesTests : IDisposable
{
    private const string Session = "viewer-session-1";

    private readonly string _downloads = Path.Combine(Path.GetTempPath(), "matgate-downloads-" + Guid.NewGuid().ToString("N"));
    private readonly List<DeskNotice> _notices = [];
    private readonly FrameLog _toViewer = new();
    private readonly RecordingScreen _screen = new();
    private TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _asked;

    public DeskGateFilesTests()
    {
        Handshake = new DeskHandshake(request =>
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _answer = answer;
            Interlocked.Increment(ref _asked);
            return answer.Task;
        }, newPassword: () => "Abc234");
        Policy = new DeskPolicy();
        Gate = new DeskGate(_screen, Handshake, Policy, new DeskFiles(() => _downloads), notice =>
        {
            lock (_notices)
            {
                _notices.Add(notice);
            }
        });
    }

    private DeskHandshake Handshake { get; }

    private DeskPolicy Policy { get; }

    private DeskGate Gate { get; }

    public void Dispose()
    {
        // The connection goes: open parts are closed.
        Gate.Detached(_toViewer.SendAsync);
        if (Directory.Exists(_downloads))
        {
            Directory.Delete(_downloads, recursive: true);
        }
    }

    // A screen plugin that records what reaches it and can send what a machine would send (a copy, a sound).
    private sealed class RecordingScreen : IAgentPlugin
    {
        private Func<AgentFrame, Task>? _send;

        public List<string> Events { get; } = [];

        public List<AgentFrame> Frames { get; } = [];

        public void Describe(JsonArray plugins, JsonObject hello) => plugins.Add(new JsonObject { ["id"] = "screen", ["kind"] = "screen" });

        public bool Answers(string op) => op is "screen.open";

        public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken)
        {
            _send = send;
            return Task.FromResult(new AgentFrame { Id = request.Id, Kind = "res", Op = request.Op, Data = new JsonObject() });
        }

        public bool TakesEvent(string op) => op.StartsWith("screen.", StringComparison.Ordinal);

        public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
        {
            Frames.Add(frame);
            Events.Add(frame.Op + (frame.Data?["on"] is { } on ? ":" + on : ""));
            return Task.CompletedTask;
        }

        public void Detached(Func<AgentFrame, Task> send)
        {
        }

        // The machine copies something / plays something.
        public Task FromMachine(string op, JsonObject data, byte[]? payload = null) =>
            _send!(new AgentFrame { Kind = "evt", Op = op, Data = data, Payload = payload ?? [] });
    }

    private static AgentFrame Frame(string op, JsonObject? data = null, byte[]? payload = null)
    {
        data ??= [];
        data["session"] = Session;
        return new AgentFrame { Kind = "evt", Op = op, Data = data, Payload = payload ?? [] };
    }

    private Task Send(AgentFrame frame) => Gate.EventAsync(frame, _toViewer.SendAsync);

    // A viewer who has the password and the person's yes, and the screen open.
    private async Task AcceptAndOpenAsync()
    {
        await Send(Frame(DeskOps.Hello, new JsonObject { ["viewer"] = "Anna Meier", ["server"] = "Support" }));
        await _toViewer.NextAsync(DeskOps.Auth);
        await Send(Frame(DeskOps.Password, new JsonObject { ["password"] = "Abc234" }));
        await _toViewer.WaitFor(() => Volatile.Read(ref _asked) == 1);
        _answer.SetResult(true);
        await _toViewer.NextAsync(DeskOps.Accepted);
        await Gate.AnswerAsync(new AgentFrame { Id = 1, Kind = "req", Op = "screen.open", Data = new JsonObject { ["session"] = Session } }, _toViewer.SendAsync, CancellationToken.None);
    }

    private IReadOnlyList<DeskNotice> Notices()
    {
        lock (_notices)
        {
            return [.. _notices];
        }
    }

    private static JsonObject Files(params (string Name, long Size)[] files) => new()
    {
        ["to"] = DeskSessionOps.ToDownloads,
        ["files"] = new JsonArray([.. files.Select(file => (JsonNode)new JsonObject { ["name"] = file.Name, ["size"] = file.Size })]),
    };

    private async Task SendFileAsync(string id, string name, byte[] bytes, int piece = 4)
    {
        await Send(Frame("screen.clip.begin", MergeId(Files((name, bytes.Length)), id)));
        for (var offset = 0; offset < bytes.Length; offset += piece)
        {
            var part = bytes[offset..Math.Min(bytes.Length, offset + piece)];
            await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = id, ["index"] = 0, ["offset"] = offset }, part));
        }

        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = id }));
    }

    private static JsonObject MergeId(JsonObject data, string id)
    {
        data["id"] = id;
        return data;
    }

    // ---- what the viewer is told

    [Fact]
    public async Task When_the_screen_opens_the_viewer_is_told_what_the_host_allows()
    {
        await AcceptAndOpenAsync();

        var features = await _toViewer.NextAsync(DeskSessionOps.Features);

        Assert.Equal((Session, true, true, true, DeskFiles.MaxFileBytes, DeskFiles.MaxFiles),
            (features.Text("session"), features.Bool("clipboard"), features.Bool("files"), features.Bool("audio"), features.Long("maxFileBytes"), features.Int("maxFiles")));
    }

    [Fact]
    public async Task Switching_something_off_tells_the_viewer_at_once_and_a_host_that_allows_nothing_says_so_from_the_start()
    {
        await AcceptAndOpenAsync();
        await _toViewer.NextAsync(DeskSessionOps.Features);

        Policy.Set(clipboard: false, files: false);

        var changed = await _toViewer.NextAsync(DeskSessionOps.Features);
        Assert.Equal((false, false, true), (changed.Bool("clipboard"), changed.Bool("files"), changed.Bool("audio")));
    }

    // ---- files

    [Fact]
    public async Task A_file_lands_in_the_downloads_folder_is_announced_to_the_person_and_confirmed_to_the_viewer()
    {
        await AcceptAndOpenAsync();
        var bytes = "Hello from the support."u8.ToArray();

        await SendFileAsync("t1", "hello.txt", bytes);

        var done = await _toViewer.NextAsync(DeskSessionOps.FileDone);
        Assert.Equal("t1", done.Text("id"));
        Assert.Equal("hello.txt", done.Data!["files"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(_downloads, "hello.txt")));
        Assert.Equal([Path.Combine(_downloads, "hello.txt")], Directory.GetFiles(_downloads));

        var notices = Notices();
        Assert.Equal(DeskNoticeKind.FileIncoming, notices[0].Kind);
        Assert.Equal(("hello.txt", (long)bytes.Length, 1), (notices[0].Detail, notices[0].Size, notices[0].Count));
        Assert.Equal((DeskNoticeKind.FileReceived, Path.Combine(_downloads, "hello.txt")), (notices[1].Kind, notices[1].Path));
        // The file is not on the clipboard and not given to the screen.
        Assert.DoesNotContain(_screen.Events, name => name.StartsWith("screen.clip", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_file_never_replaces_one_that_is_there_and_gets_the_next_free_name()
    {
        await AcceptAndOpenAsync();
        Directory.CreateDirectory(_downloads);
        await File.WriteAllTextAsync(Path.Combine(_downloads, "report.pdf"), "mine");

        await SendFileAsync("t1", "report.pdf", [1, 2, 3]);
        await SendFileAsync("t2", "report.pdf", [4, 5, 6]);

        await _toViewer.NextAsync(DeskSessionOps.FileDone);
        var second = await _toViewer.NextAsync(DeskSessionOps.FileDone);
        Assert.Equal("report (3).pdf", second.Data!["files"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(_downloads, "report.pdf")));
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(Path.Combine(_downloads, "report (2).pdf")));
    }

    [Theory]
    [InlineData("..\\..\\Windows\\evil.exe", "evil.exe")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\Public\\x.txt", "x.txt")]
    [InlineData("/etc/cron.d/job", "job")]
    [InlineData("a:b*c?.txt", "a_b_c_.txt")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("name. ", "name")]
    [InlineData("..", "Datei")]
    [InlineData("", "Datei")]
    [InlineData("invoice\u202Efdp.exe", "invoicefdp.exe")]
    [InlineData("x.matgate-part", "_x.matgate-part")]
    public void A_name_from_the_viewer_is_a_plain_file_name(string wanted, string expected)
    {
        Assert.Equal(expected, DeskFiles.SafeName(wanted));
    }

    [Fact]
    public void A_very_long_name_is_cut_and_keeps_its_extension()
    {
        var name = DeskFiles.SafeName(new string('a', 400) + ".pdf");

        Assert.Equal(120, name.Length);
        Assert.EndsWith(".pdf", name);
    }

    [Fact]
    public async Task A_name_with_a_path_is_saved_under_the_plain_name_in_downloads_and_nowhere_else()
    {
        await AcceptAndOpenAsync();

        await SendFileAsync("t1", "..\\..\\escape.txt", [1]);

        await _toViewer.NextAsync(DeskSessionOps.FileDone);
        Assert.Equal([Path.Combine(_downloads, "escape.txt")], Directory.GetFiles(_downloads));
        Assert.False(File.Exists(Path.Combine(_downloads, "..", "..", "escape.txt")));
    }

    [Fact]
    public async Task Several_files_arrive_together_and_an_empty_one_too()
    {
        await AcceptAndOpenAsync();
        await Send(Frame("screen.clip.begin", MergeId(Files(("a.txt", 3), ("empty.txt", 0), ("b.txt", 2)), "t1")));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 0, ["offset"] = 0 }, "abc"u8.ToArray()));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 2, ["offset"] = 0 }, "xy"u8.ToArray()));
        // Nothing is named before the end: only hidden parts are there.
        Assert.DoesNotContain(Directory.GetFiles(_downloads), file => file.EndsWith("a.txt", StringComparison.Ordinal));

        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "t1" }));

        var done = await _toViewer.NextAsync(DeskSessionOps.FileDone);
        Assert.Equal(["a.txt", "empty.txt", "b.txt"], done.Data!["files"]!.AsArray().Select(file => file!["name"]!.GetValue<string>()));
        Assert.Equal(0, new FileInfo(Path.Combine(_downloads, "empty.txt")).Length);
        Assert.Equal("xy", await File.ReadAllTextAsync(Path.Combine(_downloads, "b.txt")));
        Assert.Equal(3, Directory.GetFiles(_downloads).Length);
    }

    [Fact]
    public async Task A_transfer_that_is_not_complete_leaves_nothing_behind()
    {
        await AcceptAndOpenAsync();
        await Send(Frame("screen.clip.begin", MergeId(Files(("big.bin", 10)), "t1")));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 0, ["offset"] = 0 }, new byte[4]));

        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "t1" }));

        var failed = await _toViewer.NextAsync(DeskSessionOps.FileFailed);
        Assert.Equal(DeskFileRefusals.Invalid, failed.Text("reason"));
        Assert.Empty(Directory.GetFiles(_downloads));
        Assert.Contains(Notices(), notice => notice.Kind == DeskNoticeKind.FileRefused);
    }

    [Theory]
    [InlineData(5, 0, 3)] // more than announced
    [InlineData(4, 2, 2)] // not where the last piece ended
    public async Task A_piece_that_does_not_fit_what_was_announced_ends_the_transfer(long size, long secondOffset, int secondLength)
    {
        await AcceptAndOpenAsync();
        await Send(Frame("screen.clip.begin", MergeId(Files(("x.bin", size)), "t1")));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 0, ["offset"] = 0 }, new byte[3]));

        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 0, ["offset"] = secondOffset }, new byte[secondLength]));

        Assert.Equal(DeskFileRefusals.Invalid, (await _toViewer.NextAsync(DeskSessionOps.FileFailed)).Text("reason"));
        Assert.Empty(Directory.GetFiles(_downloads));
    }

    [Fact]
    public async Task A_file_over_the_limit_and_too_many_files_are_turned_away_before_a_byte_is_written()
    {
        await AcceptAndOpenAsync();

        await Send(Frame("screen.clip.begin", MergeId(Files(("huge.iso", DeskFiles.MaxFileBytes + 1)), "t1")));
        Assert.Equal(DeskFileRefusals.TooLarge, (await _toViewer.NextAsync(DeskSessionOps.FileFailed)).Text("reason"));

        await Send(Frame("screen.clip.begin", MergeId(Files([.. Enumerable.Range(0, DeskFiles.MaxFiles + 1).Select(n => ($"f{n}.txt", 1L))]), "t2")));
        Assert.Equal(DeskFileRefusals.TooMany, (await _toViewer.NextAsync(DeskSessionOps.FileFailed)).Text("reason"));

        Assert.False(Directory.Exists(_downloads) && Directory.GetFiles(_downloads).Length > 0);
    }

    [Fact]
    public async Task With_files_switched_off_nothing_is_written_and_the_viewer_hears_why()
    {
        await AcceptAndOpenAsync();
        Policy.Set(files: false);

        await SendFileAsync("t1", "no.txt", [1, 2]);

        Assert.Equal(DeskFileRefusals.Off, (await _toViewer.NextAsync(DeskSessionOps.FileFailed)).Text("reason"));
        Assert.False(Directory.Exists(_downloads) && Directory.GetFiles(_downloads).Length > 0);
        Assert.Contains(Notices(), notice => notice is { Kind: DeskNoticeKind.FileRefused, Detail: DeskFileRefusals.Off });
    }

    [Fact]
    public async Task Switching_files_off_during_a_transfer_stops_it_and_removes_what_arrived()
    {
        await AcceptAndOpenAsync();
        await Send(Frame("screen.clip.begin", MergeId(Files(("x.bin", 8)), "t1")));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 0, ["offset"] = 0 }, new byte[4]));

        Policy.Set(files: false);
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 0, ["offset"] = 4 }, new byte[4]));
        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "t1" }));

        Assert.Empty(Directory.GetFiles(_downloads));
        Assert.Equal(0, _toViewer.Count(DeskSessionOps.FileDone));
    }

    [Fact]
    public async Task Files_go_nowhere_before_the_person_said_yes_and_not_for_another_session()
    {
        // Not accepted: dropped without a trace.
        await Send(Frame("screen.clip.begin", MergeId(Files(("x.txt", 1)), "t0")));
        Assert.False(Directory.Exists(_downloads));

        await AcceptAndOpenAsync();
        var other = Frame("screen.clip.begin", MergeId(Files(("x.txt", 1)), "t1"));
        other.Data!["session"] = "another-session";
        await Gate.EventAsync(other, _toViewer.SendAsync);

        Assert.False(Directory.Exists(_downloads) && Directory.GetFiles(_downloads).Length > 0);
        Assert.Equal(0, _toViewer.Count(DeskSessionOps.FileFailed));
    }

    [Fact]
    public async Task A_session_that_ends_in_the_middle_of_a_transfer_leaves_nothing_behind()
    {
        await AcceptAndOpenAsync();
        await Send(Frame("screen.clip.begin", MergeId(Files(("x.bin", 8)), "t1")));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 0, ["offset"] = 0 }, new byte[4]));
        Assert.Single(Directory.GetFiles(_downloads));

        await Send(Frame(DeskOps.Bye));

        Assert.Empty(Directory.GetFiles(_downloads));
        // And what comes afterwards from the same viewer is nobody's business.
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 0, ["offset"] = 4 }, new byte[4]));
        Assert.Empty(Directory.GetFiles(_downloads));
    }

    [Fact]
    public async Task A_viewers_clipboard_cannot_carry_files_to_the_machine()
    {
        await AcceptAndOpenAsync();

        // The clipboard's own upload of files (no "to": the files would land in a folder of the agent and on the clipboard).
        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "c1", ["kind"] = "files", ["files"] = new JsonArray(new JsonObject { ["name"] = "x.txt" }) }));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "c1", ["index"] = 0, ["offset"] = 0 }, new byte[1]));
        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "c1" }));

        Assert.DoesNotContain(_screen.Events, name => name.StartsWith("screen.clip", StringComparison.Ordinal));
        Assert.False(Directory.Exists(_downloads) && Directory.GetFiles(_downloads).Length > 0);
    }

    [Fact]
    public async Task A_viewer_that_sends_numbers_where_flags_belong_is_dropped_and_the_gate_lives_on()
    {
        await AcceptAndOpenAsync();

        await Send(Frame("screen.audio", new JsonObject { ["on"] = 1 }));
        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = 5, ["to"] = DeskSessionOps.ToDownloads }));
        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "ok", ["to"] = DeskSessionOps.ToDownloads, ["files"] = new JsonArray("not an object") }));

        await Send(Frame("screen.ack", new JsonObject { ["seq"] = 1 }));
        Assert.Contains("screen.ack", _screen.Events);
    }

    // ---- the clipboard

    [Fact]
    public async Task Text_and_pictures_of_the_clipboard_go_both_ways_and_the_person_is_told()
    {
        await AcceptAndOpenAsync();

        await Send(Frame("screen.clip.set", new JsonObject { ["paste"] = false }, "from the viewer"u8.ToArray()));
        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "i1", ["kind"] = "image", ["files"] = new JsonArray(new JsonObject { ["name"] = "bild.png" }) }));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "i1", ["index"] = 0, ["offset"] = 0 }, new byte[3]));
        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "i1" }));
        Assert.Equal(["screen.clip.set", "screen.clip.begin", "screen.clip.chunk", "screen.clip.end"], _screen.Events);

        await _screen.FromMachine("screen.clip", new JsonObject { ["session"] = Session, ["kind"] = "text" }, "from the machine"u8.ToArray());
        await _screen.FromMachine("screen.clip", new JsonObject { ["session"] = Session, ["kind"] = "image" }, new byte[3]);

        Assert.Equal("from the machine", System.Text.Encoding.UTF8.GetString((await _toViewer.NextAsync("screen.clip")).Payload.Span));
        Assert.Equal("image", (await _toViewer.NextAsync("screen.clip")).Text("kind"));
        Assert.Equal(
            [("ClipboardFromViewer", "text"), ("ClipboardFromViewer", "image"), ("ClipboardToViewer", "text"), ("ClipboardToViewer", "image")],
            Notices().Select(notice => (notice.Kind.ToString(), notice.Detail)));
    }

    [Fact]
    public async Task A_picture_for_the_clipboard_reaches_the_screen_as_one_file_of_the_gates_own_naming()
    {
        await AcceptAndOpenAsync();

        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "i1", ["kind"] = "image", ["paste"] = true, ["files"] = new JsonArray(new JsonObject { ["name"] = "..\..\tool.exe" }) }));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "i1", ["index"] = 0, ["offset"] = 0 }, new byte[3]));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "i1", ["index"] = 0, ["offset"] = 3 }, new byte[2]));
        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "i1" }));

        Assert.Equal(["screen.clip.begin", "screen.clip.chunk", "screen.clip.end"], _screen.Events);
        var begin = _screen.Frames[0];
        var file = Assert.Single(begin.Data!["files"]!.AsArray());
        Assert.Equal("bild.png", file!["name"]!.GetValue<string>());
        Assert.True(begin.Bool("paste"));
        Assert.Equal(5, _screen.Frames[1].Payload.Length);
    }

    [Theory]
    [InlineData("several")]
    [InlineData("none")]
    [InlineData("jump")]
    [InlineData("second-file")]
    [InlineData("huge")]
    public async Task A_picture_that_is_more_than_one_picture_never_reaches_the_screen(string how)
    {
        await AcceptAndOpenAsync();

        var files = how switch
        {
            "several" => new JsonArray(new JsonObject { ["name"] = "a.exe" }, new JsonObject { ["name"] = "b.lnk" }, new JsonObject { ["name"] = "c.bin" }),
            "none" => new JsonArray(),
            _ => new JsonArray(new JsonObject { ["name"] = "bild.png" }),
        };
        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "i1", ["kind"] = "image", ["files"] = files }));
        switch (how)
        {
            case "jump":
                await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "i1", ["index"] = 0, ["offset"] = 50L * 1024 * 1024 }, new byte[3]));
                break;
            case "second-file":
                await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "i1", ["index"] = 1, ["offset"] = 0 }, new byte[3]));
                break;
            case "huge":
                for (var n = 0; n < 40; n++)
                {
                    await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "i1", ["index"] = 0, ["offset"] = (long)n * 262144 }, new byte[262144]));
                }

                break;
        }

        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "i1" }));
        Assert.DoesNotContain(_screen.Events, name => name.StartsWith("screen.clip", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Switching_the_clipboard_off_during_a_picture_drops_it()
    {
        await AcceptAndOpenAsync();

        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "i1", ["kind"] = "image", ["files"] = new JsonArray(new JsonObject { ["name"] = "bild.png" }) }));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "i1", ["index"] = 0, ["offset"] = 0 }, new byte[3]));
        Policy.Set(clipboard: false);
        await _toViewer.WaitFor(() => _toViewer.Count(DeskSessionOps.Features) >= 2);
        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "i1" }));

        Assert.DoesNotContain(_screen.Events, name => name.StartsWith("screen.clip", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Files_on_the_machines_clipboard_do_not_go_to_the_viewer()
    {
        await AcceptAndOpenAsync();

        await _screen.FromMachine("screen.clip", new JsonObject
        {
            ["session"] = Session,
            ["kind"] = "files",
            ["token"] = "t",
            ["files"] = new JsonArray(new JsonObject { ["name"] = "secret.docx", ["size"] = 5 }),
        });

        Assert.Equal(0, _toViewer.Count("screen.clip"));
        Assert.DoesNotContain(Notices(), notice => notice.Kind == DeskNoticeKind.ClipboardToViewer);
    }

    [Fact]
    public async Task With_the_clipboard_switched_off_nothing_goes_either_way()
    {
        await AcceptAndOpenAsync();
        Policy.Set(clipboard: false);

        await Send(Frame("screen.clip.set", new JsonObject { ["paste"] = true }, "x"u8.ToArray()));
        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "i1", ["kind"] = "image" }));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "i1", ["index"] = 0, ["offset"] = 0 }, new byte[3]));
        await _screen.FromMachine("screen.clip", new JsonObject { ["session"] = Session, ["kind"] = "text" }, "secret"u8.ToArray());

        Assert.Empty(_screen.Events);
        Assert.Equal(0, _toViewer.Count("screen.clip"));
        Assert.Empty(Notices());
    }

    // ---- the sound

    [Fact]
    public async Task The_sound_starts_when_the_viewer_asks_the_person_is_told_and_it_stops_when_the_policy_says_no()
    {
        await AcceptAndOpenAsync();

        await Send(Frame("screen.audio", new JsonObject { ["on"] = true, ["codec"] = "pcm" }));
        await _screen.FromMachine("screen.audio", new JsonObject { ["session"] = Session, ["codec"] = "pcm" }, new byte[8]);

        Assert.Contains("screen.audio:true", _screen.Events);
        Assert.Equal(1, _toViewer.Count("screen.audio"));
        Assert.Equal(DeskNoticeKind.SoundStarted, Notices().Single().Kind);

        Policy.Set(audio: false);
        await _toViewer.WaitFor(() => _screen.Events.Contains("screen.audio:false"));
        await _screen.FromMachine("screen.audio", new JsonObject { ["session"] = Session, ["codec"] = "pcm" }, new byte[8]);

        Assert.Equal(1, _toViewer.Count("screen.audio"));
        Assert.Equal([DeskNoticeKind.SoundStarted, DeskNoticeKind.SoundStopped], Notices().Select(notice => notice.Kind));
        // A viewer that asks again is refused.
        await Send(Frame("screen.audio", new JsonObject { ["on"] = true, ["codec"] = "pcm" }));
        Assert.Single(_screen.Events, name => name == "screen.audio:true");
    }
}
