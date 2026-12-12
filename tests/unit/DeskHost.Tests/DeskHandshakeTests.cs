using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Xunit;

namespace Matgate.DeskHost.Tests;

// What a desk host does with a viewer who says hello: the password, the three tries, the lock, the invitation, the question at the machine.
public sealed class DeskHandshakeTests
{
    private const string Session = "viewer-session-1";

    private sealed class Rig
    {
        private readonly Queue<TaskCompletionSource<bool>> _answers = new();

        // allowAnonymous: the program shows an anonymous connection as one (DeskHostOptions.AllowAnonymous); the rigs of these tests do.
        public Rig(string password = "Abc234", bool allowAnonymous = true)
        {
            Handshake = new DeskHandshake(Ask, () => Now, () => password) { Delay = Wait, AllowAnonymous = allowAnonymous };
        }

        // The waits for a limited session's time (step 13): the test lets each one run out.
        public List<(TimeSpan Length, TaskCompletionSource Done)> Delays { get; } = [];

        private Task Wait(TimeSpan length, CancellationToken cancellationToken)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
            lock (Delays)
            {
                Delays.Add((length, done));
            }

            return done.Task;
        }

        public (TimeSpan Length, TaskCompletionSource Done)? LastDelay
        {
            get
            {
                lock (Delays)
                {
                    return Delays.Count == 0 ? null : Delays[^1];
                }
            }
        }

        public int DelayCount
        {
            get
            {
                lock (Delays)
                {
                    return Delays.Count;
                }
            }
        }

        public DateTimeOffset Now { get; set; } = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

        public DeskHandshake Handshake { get; }

        public FrameLog Sent { get; } = new();

        public List<DeskRequest> Asked { get; } = [];

        public TaskCompletionSource<bool> Answer { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Task<bool> Ask(DeskRequest request)
        {
            Asked.Add(request);
            Answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return Answer.Task;
        }

        public Task Hello(string session = Session, bool invited = false, string viewer = "Anna Meier", string server = "Support Schmoldt IT") =>
            Handshake.EventAsync(Frame(DeskOps.Hello, session, ("viewer", viewer), ("server", server), ("inviteOwner", invited)), Sent.SendAsync);

        // Step 13: what a server or relay node sends for a viewer without an account (the viewer's own name and an invitation claimed on top - neither may count).
        public Task AnonymousHello(JsonNode? limit, string session = Session, bool anonymous = true) =>
            Handshake.EventAsync(Frame(DeskOps.Hello, session, ("viewer", "Microsoft Support"), ("server", "Desk"), ("inviteOwner", true), ("anonymous", anonymous), ("limit", limit)), Sent.SendAsync);

        // Hello, the password, the yes: the session runs.
        public async Task<AgentFrame> AcceptAnonymousAsync(JsonNode? limit)
        {
            await AnonymousHello(limit);
            await Sent.NextAsync(DeskOps.Auth);
            await Password("Abc234");
            await Sent.WaitFor(() => Asked.Count == 1);
            Answer.SetResult(true);
            return await Sent.NextAsync(DeskOps.Accepted);
        }

        public Task Password(string password, string session = Session) =>
            Handshake.EventAsync(Frame(DeskOps.Password, session, ("password", password)), Sent.SendAsync);

        public Task Bye(string session = Session) => Handshake.EventAsync(Frame(DeskOps.Bye, session), Sent.SendAsync);
    }

    private static AgentFrame Frame(string op, string session, params (string Key, JsonNode? Value)[] more)
    {
        var data = new JsonObject { ["session"] = session };
        foreach (var (key, value) in more)
        {
            data[key] = value;
        }

        return new AgentFrame { Kind = "evt", Op = op, Data = data };
    }

    [Fact]
    public async Task A_viewer_is_asked_for_the_password_then_the_person_at_the_machine_is_asked_and_says_yes()
    {
        var rig = new Rig();
        await rig.Hello();

        var auth = await rig.Sent.NextAsync(DeskOps.Auth);
        Assert.Equal((Session, true, 3), (auth.Text("session"), auth.Bool("passwordRequired"), auth.Int("attemptsLeft")));
        // Nobody is asked before the password is right.
        Assert.Empty(rig.Asked);

        await rig.Password("Abc234");
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        var request = rig.Asked.Single();
        Assert.Equal(("Anna Meier", "Support Schmoldt IT", false), (request.Viewer, request.Server, request.Invited));
        Assert.False(rig.Handshake.IsAccepted(Session));

        rig.Answer.SetResult(true);
        var accepted = await rig.Sent.NextAsync(DeskOps.Accepted);
        Assert.Equal(Session, accepted.Text("session"));
        Assert.True(rig.Handshake.IsAccepted(Session));
        Assert.False(rig.Handshake.IsAccepted("another-session"));
        Assert.True(rig.Handshake.HasSession);
    }

    [Fact]
    public async Task The_person_saying_no_is_a_denial_and_the_next_viewer_may_try()
    {
        var rig = new Rig();
        await rig.Hello();
        await rig.Sent.NextAsync(DeskOps.Auth);
        await rig.Password("Abc234");
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);

        rig.Answer.SetResult(false);
        var denied = await rig.Sent.NextAsync(DeskOps.Denied);
        Assert.Equal((Session, DeskDeniedReasons.Declined), (denied.Text("session"), denied.Text("reason")));
        Assert.False(rig.Handshake.IsAccepted(Session));
        Assert.Null(rig.Handshake.Viewer);

        await rig.Hello("viewer-session-2");
        Assert.Equal("viewer-session-2", (await rig.Sent.NextAsync(DeskOps.Auth)).Text("session"));
    }

    [Fact]
    public async Task A_wrong_password_is_asked_again_three_times_then_denied_and_locked_for_thirty_seconds()
    {
        var rig = new Rig();
        await rig.Hello();
        await rig.Sent.NextAsync(DeskOps.Auth);

        await rig.Password("wrong1");
        Assert.Equal(2, (await rig.Sent.NextAsync(DeskOps.Auth)).Int("attemptsLeft"));
        await rig.Password("wrong2");
        Assert.Equal(1, (await rig.Sent.NextAsync(DeskOps.Auth)).Int("attemptsLeft"));
        await rig.Password("wrong3");
        var denied = await rig.Sent.NextAsync(DeskOps.Denied);
        Assert.Equal(DeskDeniedReasons.Password, denied.Text("reason"));
        Assert.Empty(rig.Asked);

        // The lock: a new viewer - even with the right password in hand - is turned away without a try.
        rig.Now = rig.Now.AddSeconds(29);
        await rig.Hello("viewer-session-2");
        Assert.Equal(DeskDeniedReasons.Password, (await rig.Sent.NextAsync(DeskOps.Denied)).Text("reason"));
        Assert.Equal(0, rig.Sent.Count(DeskOps.Auth));

        rig.Now = rig.Now.AddSeconds(2);
        await rig.Hello("viewer-session-3");
        var again = await rig.Sent.NextAsync(DeskOps.Auth);
        Assert.Equal((3, "viewer-session-3"), (again.Int("attemptsLeft"), again.Text("session")));
    }

    [Fact]
    public async Task The_right_password_on_the_third_try_still_counts()
    {
        var rig = new Rig();
        await rig.Hello();
        await rig.Sent.NextAsync(DeskOps.Auth);
        await rig.Password("one");
        await rig.Sent.NextAsync(DeskOps.Auth);
        await rig.Password("two");
        await rig.Sent.NextAsync(DeskOps.Auth);

        await rig.Password("Abc234");

        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
    }

    [Fact]
    public async Task The_supporter_with_the_invitation_needs_no_password_but_the_question_stays()
    {
        var rig = new Rig();
        await rig.Hello(invited: true);

        Assert.Equal(0, rig.Sent.Count(DeskOps.Auth));
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        Assert.True(rig.Asked.Single().Invited);
        Assert.False(rig.Handshake.IsAccepted(Session));

        rig.Answer.SetResult(true);
        await rig.Sent.NextAsync(DeskOps.Accepted);
        Assert.True(rig.Handshake.IsAccepted(Session));
    }

    [Fact]
    public async Task A_password_that_nobody_asked_for_opens_nothing()
    {
        var rig = new Rig();

        // No hello before it.
        await rig.Password("Abc234");
        Assert.Empty(rig.Asked);

        // Another session's password, and one far too long to be a try.
        await rig.Hello();
        await rig.Sent.NextAsync(DeskOps.Auth);
        await rig.Password("Abc234", "somebody-else");
        await rig.Password(new string('x', 5000));
        Assert.Empty(rig.Asked);
        Assert.Equal(0, rig.Sent.Count(DeskOps.Auth));
    }

    [Fact]
    public async Task A_second_viewer_is_told_the_machine_is_busy()
    {
        var rig = new Rig();
        await rig.Hello();
        await rig.Sent.NextAsync(DeskOps.Auth);

        await rig.Hello("viewer-session-2");

        var denied = await rig.Sent.NextAsync(DeskOps.Denied);
        Assert.Equal(("viewer-session-2", DeskDeniedReasons.Busy), (denied.Text("session"), denied.Text("reason")));
        // The first one is not disturbed.
        await rig.Password("Abc234");
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
    }

    [Fact]
    public async Task A_viewer_who_leaves_during_the_question_withdraws_it_and_a_late_yes_gets_nowhere()
    {
        var rig = new Rig();
        await rig.Hello(invited: true);
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        var request = rig.Asked.Single();
        Assert.False(request.Cancelled.IsCancellationRequested);

        await rig.Bye();

        Assert.True(request.Cancelled.IsCancellationRequested);
        Assert.Null(rig.Handshake.Viewer);
        // The person says yes after all - to a viewer who is gone.
        rig.Answer.SetResult(true);
        await Task.Delay(100);
        Assert.Equal(0, rig.Sent.Count(DeskOps.Accepted));
        Assert.False(rig.Handshake.IsAccepted(Session));
    }

    [Fact]
    public async Task A_session_that_ended_stops_the_screen_and_gives_the_machine_back()
    {
        var rig = new Rig();
        var ended = new List<string>();
        rig.Handshake.AcceptedEnded = end =>
        {
            ended.Add(end.Session);
            return Task.CompletedTask;
        };
        await rig.Hello(invited: true);
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        rig.Answer.SetResult(true);
        await rig.Sent.NextAsync(DeskOps.Accepted);

        await rig.Bye();

        Assert.Equal([Session], ended);
        Assert.False(rig.Handshake.IsAccepted(Session));
        await rig.Hello("viewer-session-2", invited: true);
        await rig.Sent.WaitFor(() => rig.Asked.Count == 2);
    }

    [Fact]
    public async Task A_lost_connection_ends_the_question_like_a_bye()
    {
        var rig = new Rig();
        await rig.Hello(invited: true);
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        var request = rig.Asked.Single();

        await rig.Handshake.AbortAsync();

        Assert.True(request.Cancelled.IsCancellationRequested);
        Assert.Null(rig.Handshake.Viewer);
    }

    [Fact]
    public async Task A_new_password_makes_the_old_one_worthless()
    {
        var passwords = new Queue<string>(["First1", "Second"]);
        var now = DateTimeOffset.UtcNow;
        var handshake = new DeskHandshake(_ => Task.FromResult(true), () => now, () => passwords.Dequeue());
        var sent = new FrameLog();
        var changed = 0;
        handshake.Changed += () => changed++;

        Assert.Equal("First1", handshake.Password);
        Assert.Equal("Second", handshake.NewPassword());
        Assert.True(changed >= 1);

        await handshake.EventAsync(Frame(DeskOps.Hello, Session), sent.SendAsync);
        await handshake.EventAsync(Frame(DeskOps.Password, Session, ("password", "First1")), sent.SendAsync);
        Assert.Equal(3, (await sent.NextAsync(DeskOps.Auth)).Int("attemptsLeft"));
        Assert.Equal(2, (await sent.NextAsync(DeskOps.Auth)).Int("attemptsLeft"));
        Assert.False(handshake.IsAccepted(Session));
        await handshake.EventAsync(Frame(DeskOps.Password, Session, ("password", "Second")), sent.SendAsync);
        await sent.NextAsync(DeskOps.Accepted);
    }

    [Fact]
    public void A_password_has_six_characters_that_cannot_be_mistaken_for_each_other()
    {
        var all = string.Concat(Enumerable.Range(0, 400).Select(_ => SessionPassword.Generate()));

        Assert.Equal(6 * 400, all.Length);
        Assert.All(all, character => Assert.True(char.IsAsciiLetterOrDigit(character)));
        Assert.DoesNotContain('0', all);
        Assert.DoesNotContain('O', all);
        Assert.DoesNotContain('1', all);
        Assert.DoesNotContain('I', all);
        Assert.DoesNotContain('l', all);
        // Not the same one over and over.
        Assert.True(Enumerable.Range(0, 50).Select(_ => SessionPassword.Generate()).Distinct().Count() > 45);
    }

    // The gate in front of the screen: what the screen plugin offers, only for a viewer who was let in.
    [Fact]
    public async Task The_screen_opens_and_takes_input_only_for_the_session_that_was_accepted()
    {
        var rig = new Rig();
        var screen = new FakeScreenPlugin();
        var gate = new DeskGate(screen, rig.Handshake);
        Task<AgentFrame> Open(string session) => gate.AnswerAsync(
            new AgentFrame { Id = 7, Kind = "req", Op = "screen.open", Data = new JsonObject { ["session"] = session } }, rig.Sent.SendAsync, CancellationToken.None);

        // Nobody has been let in: no screen, no input.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(Session));
        await gate.EventAsync(Frame("screen.input", Session, ("x", 1)), rig.Sent.SendAsync);
        Assert.Empty(screen.Events);

        // Hello and the right password are not enough either: the person has not said yes.
        await gate.EventAsync(Frame(DeskOps.Hello, Session), rig.Sent.SendAsync);
        await gate.EventAsync(Frame(DeskOps.Password, Session, ("password", "Abc234")), rig.Sent.SendAsync);
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(Session));
        await gate.EventAsync(Frame("screen.input", Session, ("x", 2)), rig.Sent.SendAsync);
        Assert.Empty(screen.Events);
        Assert.Empty(screen.Opened);

        rig.Answer.SetResult(true);
        await rig.Sent.NextAsync(DeskOps.Accepted);

        // Now the accepted session - and no other - gets its screen and its input through.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open("another-session"));
        var opened = await Open(Session);
        Assert.Equal(7, opened.Id);
        await gate.EventAsync(Frame("screen.input", Session, ("x", 3)), rig.Sent.SendAsync);
        await gate.EventAsync(Frame("screen.input", "another-session", ("x", 4)), rig.Sent.SendAsync);
        Assert.Equal(["screen.input:3"], screen.Events);
        Assert.Equal([Session], screen.Opened);

        // The handshake's own events are not the screen's.
        Assert.True(gate.TakesEvent(DeskOps.Bye));
        Assert.True(gate.TakesEvent("screen.ack"));
        Assert.False(gate.TakesEvent("pty.input"));

        // The viewer leaves: the screen of that session is closed, and later input goes nowhere.
        await gate.EventAsync(Frame(DeskOps.Bye, Session), rig.Sent.SendAsync);
        Assert.Contains($"screen.close:{Session}", screen.Events);
        await gate.EventAsync(Frame("screen.input", Session, ("x", 5)), rig.Sent.SendAsync);
        Assert.DoesNotContain("screen.input:5", screen.Events);
    }

    // ---- step 13: anonymous viewers

    [Fact]
    public async Task A_host_whose_program_does_not_show_anonymous_connections_refuses_an_anonymous_viewer_without_asking_anybody()
    {
        var rig = new Rig(allowAnonymous: false);
        var ended = new List<string>();
        rig.Handshake.Ended += ended.Add;

        // A server or node that does not keep to the host's features sends one anyway: refused at once - no password, no question without the label.
        await rig.AnonymousHello(900);

        Assert.Equal(DeskDeniedReasons.Declined, (await rig.Sent.NextAsync(DeskOps.Denied)).Text("reason"));
        Assert.Equal(0, rig.Sent.Count(DeskOps.Auth));
        Assert.Empty(rig.Asked);
        Assert.Null(rig.Handshake.Viewer);
        Assert.False(rig.Handshake.ViewerAnonymous);
        Assert.Equal([Session], ended);

        // A viewer with an account is let in as before.
        await rig.Hello("viewer-session-2", invited: true);
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        Assert.False(rig.Asked.Single().Anonymous);
    }

    [Fact]
    public async Task An_anonymous_viewer_always_needs_the_password_and_is_never_named_by_itself()
    {
        var rig = new Rig();
        await rig.AnonymousHello(900);

        // "inviteOwner" came along - for an anonymous viewer it does not count: the password is asked.
        Assert.Equal(3, (await rig.Sent.NextAsync(DeskOps.Auth)).Int("attemptsLeft"));
        Assert.Empty(rig.Asked);
        Assert.True(rig.Handshake.ViewerAnonymous);
        Assert.Equal(DeskApi.AnonymousViewer, rig.Handshake.Viewer);
        Assert.True(rig.Handshake.IsAnonymous(Session));

        await rig.Password("Abc234");
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        var request = rig.Asked.Single();
        Assert.Equal((DeskApi.AnonymousViewer, "Desk", false, true), (request.Viewer, request.Server, request.Invited, request.Anonymous));
        Assert.Equal(DeskApi.AnonymousLimit, request.Limit);
        // Before the yes nothing runs yet.
        Assert.Null(rig.Handshake.SessionUntil);
        Assert.Equal(0, rig.DelayCount);
    }

    [Fact]
    public async Task The_yes_to_an_anonymous_viewer_says_until_when_and_the_host_ends_the_session_itself_when_the_time_is_up()
    {
        var rig = new Rig();
        var ended = new List<DeskSessionEnd>();
        var over = new List<string>();
        rig.Handshake.AcceptedEnded = end =>
        {
            ended.Add(end);
            return Task.CompletedTask;
        };
        rig.Handshake.Ended += over.Add;
        var start = rig.Now;

        var accepted = await rig.AcceptAnonymousAsync(900);

        var until = start + DeskApi.AnonymousLimit;
        Assert.Equal(until, accepted.Data!["until"]!.GetValue<DateTimeOffset>());
        Assert.Equal(until, rig.Handshake.SessionUntil);
        Assert.True(rig.Handshake.IsAccepted(Session));

        // The host waits in steps (a PC that slept does not stretch the time): a step that ends early changes nothing.
        await rig.Sent.WaitFor(() => rig.DelayCount == 1);
        Assert.True(rig.LastDelay!.Value.Length <= TimeSpan.FromSeconds(30));
        rig.Now = start.AddMinutes(10);
        rig.LastDelay!.Value.Done.SetResult();
        await rig.Sent.WaitFor(() => rig.DelayCount == 2);
        Assert.True(rig.Handshake.IsAccepted(Session));
        Assert.Empty(ended);

        // The time is up: the session ends with the reason the viewer is shown, on the connection it ran on.
        rig.Now = until;
        rig.LastDelay!.Value.Done.SetResult();
        await rig.Sent.WaitFor(() => ended.Count == 1);
        var end = ended.Single();
        Assert.Equal((Session, ScreenEnded.TimeLimit), (end.Session, end.Reason));
        Assert.Equal((Func<AgentFrame, Task>)rig.Sent.SendAsync, end.Send);
        Assert.Equal([Session], over);
        Assert.False(rig.Handshake.IsAccepted(Session));
        Assert.Null(rig.Handshake.SessionUntil);
        Assert.False(rig.Handshake.ViewerAnonymous);

        // Connecting again means the password and the question again.
        await rig.AnonymousHello(900, "viewer-session-2");
        Assert.Equal("viewer-session-2", (await rig.Sent.NextAsync(DeskOps.Auth)).Text("session"));
    }

    [Fact]
    public async Task A_session_that_ends_before_its_time_stops_its_timer()
    {
        var rig = new Rig();
        var ended = new List<string>();
        rig.Handshake.AcceptedEnded = end =>
        {
            ended.Add(end.Reason);
            return Task.CompletedTask;
        };
        await rig.AcceptAnonymousAsync(60);
        await rig.Sent.WaitFor(() => rig.DelayCount == 1);

        await rig.Bye();

        Assert.Equal([DeskHandshake.EndClosed], ended);
        Assert.True(rig.LastDelay!.Value.Done.Task.IsCanceled);
        await Task.Delay(50);
        Assert.Equal(1, rig.DelayCount);
    }

    [Theory]
    [InlineData(60, 60)]
    [InlineData(1, 1)]
    [InlineData(900, 900)]
    [InlineData(5000, 900)]
    [InlineData(0, 900)]
    [InlineData(-5, 900)]
    [InlineData(null, 900)]
    public async Task The_limit_of_an_anonymous_session_is_what_the_server_says_but_never_more_than_fifteen_minutes(int? limit, int seconds)
    {
        var rig = new Rig();
        var start = rig.Now;

        var accepted = await rig.AcceptAnonymousAsync(limit);

        Assert.Equal(TimeSpan.FromSeconds(seconds), rig.Asked.Single().Limit);
        Assert.Equal(start.AddSeconds(seconds), accepted.Data!["until"]!.GetValue<DateTimeOffset>());
    }

    [Fact]
    public async Task A_limit_that_is_not_a_number_is_the_whole_limit()
    {
        var rig = new Rig();

        await rig.AcceptAnonymousAsync("10");

        Assert.Equal(DeskApi.AnonymousLimit, rig.Asked.Single().Limit);
    }

    [Fact]
    public async Task A_viewer_with_an_account_stays_unlimited_and_as_before_whatever_limit_the_hello_carries()
    {
        var rig = new Rig();
        await rig.AnonymousHello(60, anonymous: false);

        // Not anonymous: the invitation counts (no password) and the name is the one the server gave.
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        Assert.Equal(0, rig.Sent.Count(DeskOps.Auth));
        var request = rig.Asked.Single();
        Assert.Equal(("Microsoft Support", true, false, (TimeSpan?)null), (request.Viewer, request.Invited, request.Anonymous, request.Limit));
        Assert.False(rig.Handshake.ViewerAnonymous);

        rig.Answer.SetResult(true);
        var accepted = await rig.Sent.NextAsync(DeskOps.Accepted);
        Assert.False(accepted.Data!.ContainsKey("until"));
        Assert.Null(rig.Handshake.SessionUntil);
        await Task.Delay(50);
        Assert.Equal(0, rig.DelayCount);
    }

    [Fact]
    public async Task A_session_belongs_to_the_connection_its_hello_came_on()
    {
        var rig = new Rig();
        var other = new FrameLog();
        await rig.AnonymousHello(900);
        await rig.Sent.NextAsync(DeskOps.Auth);

        // The password from another connection opens nothing, and that connection going does not end the session.
        await rig.Handshake.EventAsync(Frame(DeskOps.Password, Session, ("password", "Abc234")), other.SendAsync);
        await Task.Delay(50);
        Assert.Empty(rig.Asked);
        await rig.Handshake.AbortAsync(other.SendAsync);
        Assert.Equal(DeskApi.AnonymousViewer, rig.Handshake.Viewer);

        await rig.Password("Abc234");
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        rig.Answer.SetResult(true);
        await rig.Sent.NextAsync(DeskOps.Accepted);
        Assert.True(rig.Handshake.IsAccepted(Session, rig.Sent.SendAsync));
        Assert.False(rig.Handshake.IsAccepted(Session, other.SendAsync));
        Assert.Equal((Func<AgentFrame, Task>)rig.Sent.SendAsync, rig.Handshake.SenderOf(Session));

        // But a bye from the server on either connection ends it; and the connection it came on going ends it too.
        await rig.Handshake.EventAsync(Frame(DeskOps.Bye, Session), other.SendAsync);
        Assert.False(rig.Handshake.HasSession);

        await rig.Hello("viewer-session-2", invited: true);
        await rig.Sent.WaitFor(() => rig.Asked.Count == 2);
        rig.Answer.SetResult(true);
        await rig.Sent.NextAsync(DeskOps.Accepted);
        await rig.Handshake.AbortAsync(rig.Sent.SendAsync);
        Assert.False(rig.Handshake.HasSession);
        Assert.Equal(0, other.Count(DeskOps.Accepted) + other.Count(DeskOps.Auth));
    }

    [Fact]
    public async Task Ended_is_told_for_a_hello_that_is_turned_away_and_for_a_no()
    {
        var rig = new Rig();
        var over = new List<string>();
        rig.Handshake.Ended += over.Add;
        await rig.Hello();
        await rig.Sent.NextAsync(DeskOps.Auth);

        await rig.Hello("viewer-session-2");
        await rig.Sent.NextAsync(DeskOps.Denied);
        Assert.Equal(["viewer-session-2"], over);

        await rig.Password("Abc234");
        await rig.Sent.WaitFor(() => rig.Asked.Count == 1);
        rig.Answer.SetResult(false);
        await rig.Sent.NextAsync(DeskOps.Denied);
        await rig.Sent.WaitFor(() => over.Count == 2);
        Assert.Equal(["viewer-session-2", Session], over);
    }

    [Fact]
    public async Task Permanent_access_is_never_asked_for_an_anonymous_viewer()
    {
        var rig = new Rig();
        var asked = 0;
        var permanent = new DeskPermanentHost(_ =>
        {
            asked++;
            return Task.FromResult(false);
        }, (_, _) => Task.FromResult(new DeskPermanentResult(false, null, null)), rig.Handshake.IsAccepted, () => null);
        var gate = new DeskGate(new FakeScreenPlugin(), rig.Handshake, permanent: permanent);
        await rig.AcceptAnonymousAsync(900);

        await gate.EventAsync(Frame(DeskOps.OfferPermanent, Session, ("offer", "offer-1"), ("supporter", "Max"), ("server", "Desk")), rig.Sent.SendAsync);

        await Task.Delay(100);
        Assert.Equal(0, asked);
        Assert.Equal(DeskPermanentStep.Idle, permanent.Step);
    }

    [Fact]
    public void The_host_says_it_knows_anonymous_viewers_and_relay_legs_only_when_it_opens_them()
    {
        var rig = new Rig();
        string[] Features(DeskGate gate)
        {
            var hello = new JsonObject();
            gate.Describe([], hello);
            return hello["deskFeatures"]!.AsArray().Select(feature => feature!.GetValue<string>()).ToArray();
        }

        Assert.Equal([DeskApi.HostFeatureViewMode, DeskApi.HostFeatureAnonymous], Features(new DeskGate(new FakeScreenPlugin(), rig.Handshake)));
        Assert.Equal([DeskApi.HostFeatureViewMode, DeskApi.HostFeatureAnonymous, DeskApi.HostFeatureRelay],
            Features(new DeskGate(new FakeScreenPlugin(), new DeskHandshake(_ => Task.FromResult(false)) { AllowAnonymous = true }, relay: _ => Task.CompletedTask)));
        // A program that did not opt in (its window does not show "ANONYME VERBINDUNG") does not say it, whatever else it can.
        Assert.Equal([DeskApi.HostFeatureViewMode], Features(new DeskGate(new FakeScreenPlugin(), new Rig(allowAnonymous: false).Handshake)));
        Assert.Equal([DeskApi.HostFeatureViewMode, DeskApi.HostFeatureRelay],
            Features(new DeskGate(new FakeScreenPlugin(), new DeskHandshake(_ => Task.FromResult(false)), relay: _ => Task.CompletedTask)));
    }
}
