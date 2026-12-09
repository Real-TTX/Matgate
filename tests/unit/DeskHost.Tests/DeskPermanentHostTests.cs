using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Matgate.Agent.Install;
using Xunit;

namespace Matgate.DeskHost.Tests;

// Step 11 B (docs/thixdesk-plan.md): the host's side of "Dauerhafter Zugriff aus QuickDesk" - the question to the person, the permit only after their yes and only for that offer, the installer's
// way (arguments without secrets, the question for administrator rights, nothing left behind), and the agent that removes itself when its device was taken away.
public sealed class DeskPermanentHostTests : IDisposable
{
    private const string Session = "s1";
    private const string Permit = DeskApi.PermitPrefix + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matgate-permanent-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        ElevatedAgent.RunnerForTests = null;
        AgentPackage.HandlerForTests = null;
        if (Directory.Exists(_folder))
        {
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class Rig
    {
        public Rig(bool accepted = true, Func<DeskPermanentGrant, CancellationToken, Task<DeskPermanentResult>>? install = null)
        {
            Accepted = accepted;
            Host = new DeskPermanentHost(
                request =>
                {
                    Asked.Add(request);
                    Answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    return Answer.Task;
                },
                install ?? ((grant, _) =>
                {
                    Installed.Add(grant);
                    return Task.FromResult(new DeskPermanentResult(true));
                }),
                session => Accepted && session == Session);
        }

        public DeskPermanentHost Host { get; }

        public bool Accepted { get; set; }

        public List<DeskPermanentRequest> Asked { get; } = [];

        public List<DeskPermanentGrant> Installed { get; } = [];

        public TaskCompletionSource<bool> Answer { get; private set; } = new();

        public List<AgentFrame> Sent { get; } = [];

        public Task Send(AgentFrame frame)
        {
            lock (Sent)
            {
                Sent.Add(frame);
            }

            return Task.CompletedTask;
        }

        public Task OfferAsync(string offer = "o1", string supporter = "Anna Meier", string server = "Matgate", string session = Session) =>
            Host.EventAsync(Event(DeskOps.OfferPermanent, new JsonObject { ["session"] = session, ["offer"] = offer, ["supporter"] = supporter, ["server"] = server }), Send);

        public Task PermitAsync(string offer = "o1", string permit = Permit, string session = Session) =>
            Host.EventAsync(Event(DeskOps.Permit, new JsonObject { ["session"] = session, ["offer"] = offer, ["permit"] = permit, ["expiresIn"] = 600 }), Send);

        public Task CancelAsync(string offer = "o1") =>
            Host.EventAsync(Event(DeskOps.PermanentCancel, new JsonObject { ["session"] = Session, ["offer"] = offer }), Send);

        public AgentFrame[] Frames(string op)
        {
            lock (Sent)
            {
                return [.. Sent.Where(frame => frame.Op == op)];
            }
        }

        public async Task WaitFor(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("The condition did not come true.");
                }

                await Task.Delay(10);
            }
        }

        private static AgentFrame Event(string op, JsonObject data) => new() { Kind = "evt", Op = op, Data = data };
    }

    [Fact]
    public async Task The_person_is_asked_by_name_says_yes_and_only_then_the_installer_runs_with_the_permit()
    {
        var rig = new Rig();

        await rig.OfferAsync();
        await rig.WaitFor(() => rig.Asked.Count == 1);
        Assert.Equal(("Anna Meier", "Matgate"), (rig.Asked[0].Supporter, rig.Asked[0].Server));
        Assert.Equal((DeskPermanentStep.Asking, "Anna Meier"), (rig.Host.Step, rig.Host.Supporter));
        // Nothing is installed, nothing answered, before the person says so - and a permit that is sent meanwhile is no yes.
        await rig.PermitAsync();
        Assert.Empty(rig.Installed);
        Assert.Empty(rig.Frames(DeskOps.PermanentReply));

        rig.Answer.SetResult(true);
        await rig.WaitFor(() => rig.Frames(DeskOps.PermanentReply).Length == 1);
        var reply = rig.Frames(DeskOps.PermanentReply)[0].Data!;
        Assert.Equal(("o1", true, Session), (reply["offer"]!.GetValue<string>(), reply["allow"]!.GetValue<bool>(), reply["session"]!.GetValue<string>()));
        Assert.Empty(rig.Installed);

        await rig.PermitAsync();
        await rig.WaitFor(() => rig.Frames(DeskOps.PermitResult).Length == 1);
        var grant = Assert.Single(rig.Installed);
        Assert.Equal((Permit, "Anna Meier", "Matgate"), (grant.Permit, grant.Supporter, grant.Server));
        Assert.True(rig.Frames(DeskOps.PermitResult)[0].Data!["ok"]!.GetValue<bool>());
        Assert.Equal(DeskPermanentStep.Done, rig.Host.Step);
        Assert.True(rig.Host.Result!.Ok);

        // The permit is used once: a second one is ignored.
        await rig.PermitAsync();
        await Task.Delay(100);
        Assert.Single(rig.Installed);
    }

    [Fact]
    public async Task A_no_installs_nothing_and_a_permit_after_it_is_ignored()
    {
        var rig = new Rig();
        await rig.OfferAsync();
        await rig.WaitFor(() => rig.Asked.Count == 1);

        rig.Answer.SetResult(false);
        await rig.WaitFor(() => rig.Frames(DeskOps.PermanentReply).Length == 1);
        Assert.False(rig.Frames(DeskOps.PermanentReply)[0].Data!["allow"]!.GetValue<bool>());
        Assert.Equal(DeskPermanentStep.Idle, rig.Host.Step);

        await rig.PermitAsync();
        await Task.Delay(100);
        Assert.Empty(rig.Installed);
        Assert.Empty(rig.Frames(DeskOps.PermitResult));
    }

    [Fact]
    public async Task A_dialog_that_fails_is_a_no()
    {
        var host = new DeskPermanentHost(_ => throw new InvalidOperationException("no window"), (_, _) => Task.FromResult(new DeskPermanentResult(true)), _ => true);
        var sent = new List<AgentFrame>();

        await host.EventAsync(new AgentFrame { Kind = "evt", Op = DeskOps.OfferPermanent, Data = new JsonObject { ["session"] = Session, ["offer"] = "o1", ["supporter"] = "A", ["server"] = "S" } }, frame =>
        {
            lock (sent)
            {
                sent.Add(frame);
            }

            return Task.CompletedTask;
        });

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (true)
        {
            lock (sent)
            {
                if (sent.Count > 0)
                {
                    break;
                }
            }

            Assert.True(DateTime.UtcNow < deadline, "No answer came.");
            await Task.Delay(10);
        }

        Assert.False(sent[0].Data!["allow"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Without_an_accepted_session_nothing_is_asked_and_one_question_at_a_time()
    {
        var rig = new Rig(accepted: false);
        await rig.OfferAsync();
        await Task.Delay(100);
        Assert.Empty(rig.Asked);

        // A session that is not the accepted one.
        rig.Accepted = true;
        await rig.OfferAsync(session: "other");
        await Task.Delay(100);
        Assert.Empty(rig.Asked);

        await rig.OfferAsync();
        await rig.WaitFor(() => rig.Asked.Count == 1);
        await rig.OfferAsync("o2");
        await Task.Delay(100);
        Assert.Single(rig.Asked);
    }

    [Fact]
    public async Task A_permit_for_another_offer_or_session_or_one_that_is_no_permit_is_ignored()
    {
        var rig = new Rig();
        await rig.OfferAsync();
        await rig.WaitFor(() => rig.Asked.Count == 1);
        rig.Answer.SetResult(true);
        await rig.WaitFor(() => rig.Frames(DeskOps.PermanentReply).Length == 1);

        await rig.PermitAsync("o2");
        await rig.PermitAsync(session: "other");
        await rig.PermitAsync(permit: "not-a-permit");
        await rig.PermitAsync(permit: "");
        await Task.Delay(150);
        Assert.Empty(rig.Installed);

        await rig.PermitAsync();
        await rig.WaitFor(() => rig.Installed.Count == 1);
    }

    [Fact]
    public async Task The_question_closes_when_it_is_withdrawn_and_a_late_yes_is_no_yes()
    {
        var rig = new Rig();
        await rig.OfferAsync();
        await rig.WaitFor(() => rig.Asked.Count == 1);
        var request = rig.Asked[0];

        await rig.CancelAsync();
        Assert.True(request.Cancelled.IsCancellationRequested);
        Assert.Equal(DeskPermanentStep.Idle, rig.Host.Step);

        rig.Answer.SetResult(true);
        await Task.Delay(150);
        // The server dropped the offer: nothing is answered and no permit would be taken.
        Assert.Empty(rig.Frames(DeskOps.PermanentReply));
        await rig.PermitAsync();
        await Task.Delay(100);
        Assert.Empty(rig.Installed);
    }

    [Fact]
    public async Task The_question_closes_when_the_session_ends()
    {
        var rig = new Rig();
        await rig.OfferAsync();
        await rig.WaitFor(() => rig.Asked.Count == 1);

        rig.Host.SessionEnded(Session);

        Assert.True(rig.Asked[0].Cancelled.IsCancellationRequested);
        Assert.Equal(DeskPermanentStep.Idle, rig.Host.Step);
    }

    [Fact]
    public async Task What_a_supporter_or_a_server_calls_itself_is_cleaned_before_it_reaches_the_screen()
    {
        var rig = new Rig();

        await rig.OfferAsync(supporter: "‮evil\u0007\r\n" + new string('x', 100), server: "  ​bank.example  ");

        await rig.WaitFor(() => rig.Asked.Count == 1);
        var asked = rig.Asked[0];
        Assert.Equal(60, asked.Supporter.Length);
        Assert.DoesNotContain('‮', asked.Supporter);
        Assert.DoesNotContain('\n', asked.Supporter);
        Assert.Equal("bank.example", asked.Server);
        // Nothing left: "?".
        Assert.Equal("?", DeskPermanentHost.Clean("\u0001‮", "?"));
    }

    [Fact]
    public async Task A_failed_or_declined_installation_is_reported_with_its_reason_and_nothing_stays_pending()
    {
        foreach (var (result, reason) in new[]
        {
            (new DeskPermanentResult(false, DeskPermanentResult.Cancelled, "declined"), "cancelled"),
            (new DeskPermanentResult(false, DeskPermanentResult.InstallFailed, "broken"), "install_failed"),
            (new DeskPermanentResult(false), "install_failed"),
        })
        {
            var rig = new Rig(install: (_, _) => Task.FromResult(result));
            await rig.OfferAsync();
            await rig.WaitFor(() => rig.Asked.Count == 1);
            rig.Answer.SetResult(true);
            await rig.WaitFor(() => rig.Frames(DeskOps.PermanentReply).Length == 1);
            await rig.PermitAsync();
            await rig.WaitFor(() => rig.Frames(DeskOps.PermitResult).Length == 1);

            var data = rig.Frames(DeskOps.PermitResult)[0].Data!;
            Assert.Equal((false, reason), (data["ok"]!.GetValue<bool>(), data["reason"]!.GetValue<string>()));
            Assert.Equal(DeskPermanentStep.Failed, rig.Host.Step);
        }

        // An installer that throws is a failure too, not a crash of the host.
        var throwing = new Rig(install: (_, _) => throw new IOException("disk"));
        await throwing.OfferAsync();
        await throwing.WaitFor(() => throwing.Asked.Count == 1);
        throwing.Answer.SetResult(true);
        await throwing.WaitFor(() => throwing.Frames(DeskOps.PermanentReply).Length == 1);
        await throwing.PermitAsync();
        await throwing.WaitFor(() => throwing.Frames(DeskOps.PermitResult).Length == 1);
        Assert.Equal("install_failed", throwing.Frames(DeskOps.PermitResult)[0].Data!["reason"]!.GetValue<string>());
    }

    [Fact]
    public void A_host_offers_the_feature_only_with_both_callbacks()
    {
        var both = new Matgate.Agent.Desk.DeskHost(new DeskHostOptions
        {
            Server = new Uri("http://127.0.0.1:1"),
            Confirm = _ => Task.FromResult(false),
            ConfirmPermanent = _ => Task.FromResult(false),
            InstallPermanent = (_, _) => Task.FromResult(new DeskPermanentResult(true)),
        });
        var onlyAsk = new Matgate.Agent.Desk.DeskHost(new DeskHostOptions { Server = new Uri("http://127.0.0.1:1"), Confirm = _ => Task.FromResult(false), ConfirmPermanent = _ => Task.FromResult(false) });
        var neither = new Matgate.Agent.Desk.DeskHost(new DeskHostOptions { Server = new Uri("http://127.0.0.1:1"), Confirm = _ => Task.FromResult(false) });

        Assert.NotNull(both.Permanent);
        Assert.Null(onlyAsk.Permanent);
        Assert.Null(neither.Permanent);
    }

    // ---- the installer's way

    [Fact]
    public void The_setup_arguments_carry_no_secret_and_name_the_supporter_and_the_server()
    {
        var arguments = PermanentInstaller.SetupArguments(new Uri("https://desk.example.com/"), "KUNDE-PC", Path.Combine(_folder, "x.permit"), "Anna Meier", "Support Schmoldt IT");

        Assert.Equal("setup", arguments[0]);
        Assert.Contains("--desk", arguments);
        Assert.Equal("https://desk.example.com", arguments[arguments.ToList().IndexOf("--matgate-url") + 1]);
        Assert.Equal("Anna Meier", arguments[arguments.ToList().IndexOf("--supporter") + 1]);
        Assert.Equal("Support Schmoldt IT", arguments[arguments.ToList().IndexOf("--server-name") + 1]);
        Assert.Equal(DeviceOrigins.QuickDesk, arguments[arguments.ToList().IndexOf("--origin") + 1]);
        Assert.DoesNotContain(arguments, argument => argument.Contains(DeskApi.PermitPrefix) || argument.Contains("--token", StringComparison.Ordinal) && argument != "--token-file");
        Assert.DoesNotContain("--token-file", arguments);
    }

    [Theory]
    [InlineData(0, true, null)]
    [InlineData(3, true, null)]
    [InlineData(4, false, "install_failed")]
    [InlineData(5, false, "install_failed")]
    [InlineData(6, false, "install_failed")]
    [InlineData(7, false, "install_failed")]
    [InlineData(8, false, "install_failed")]
    [InlineData(97, false, "install_failed")]
    [InlineData(42, false, "install_failed")]
    public void The_exit_code_of_the_setup_is_told_in_words(int exit, bool ok, string? reason)
    {
        var result = PermanentInstaller.ResultOf(exit);

        Assert.Equal((ok, reason), (result.Ok, result.Reason));
        Assert.Equal(!ok, !string.IsNullOrEmpty(result.Message));
    }

    // A release of the agent, as the installer loads it: its manifest and the program.
    private sealed class FakeRelease(byte[] program, string version) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsolutePath);
            var name = request.RequestUri.AbsolutePath.Split('/')[^1];
            if (name == AgentPackage.ManifestName(AgentPackage.Platform!))
            {
                var manifest = new JsonObject { ["version"] = version, ["sha256"] = Convert.ToHexString(SHA256.HashData(program)), ["size"] = program.Length };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest.ToJsonString(), Encoding.UTF8, "application/json") });
            }

            return Task.FromResult(name == AgentPackage.ProgramName(AgentPackage.Platform!)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(program) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static DeskPermanentGrant Grant() => new(Permit, "Anna Meier", "Support Schmoldt IT", 600);

    [Fact]
    public async Task The_installer_loads_the_checked_agent_runs_the_setup_elevated_with_the_permit_in_a_file_and_leaves_nothing_behind()
    {
        if (AgentPackage.Platform is null)
        {
            return;
        }

        var program = Encoding.UTF8.GetBytes("not really an agent");
        AgentPackage.HandlerForTests = () => new FakeRelease(program, "0.20.0.5");
        IReadOnlyList<string>? seen = null;
        string? fileText = null;
        ElevatedAgent.RunnerForTests = (path, arguments, _) =>
        {
            seen = arguments;
            // While the setup runs the permit is in a file of its own - not on the command line.
            fileText = File.ReadAllText(arguments[arguments.ToList().IndexOf("--permit-file") + 1]);
            Assert.True(File.Exists(path));
            return Task.FromResult(0);
        };

        var result = await PermanentInstaller.InstallAsync(new Uri("https://desk.example.com"), Grant(), _folder, "Test", null, CancellationToken.None, "KUNDE-PC");

        Assert.True(result.Ok);
        Assert.Equal(Permit, fileText);
        Assert.DoesNotContain(seen!, argument => argument.Contains(Permit));
        var file = seen![seen.ToList().IndexOf("--permit-file") + 1];
        Assert.False(File.Exists(file), "The file with the permit stays behind.");
        Assert.Equal("KUNDE-PC", seen[seen.ToList().IndexOf("--name") + 1]);
    }

    [Fact]
    public async Task When_the_question_for_administrator_rights_is_declined_it_says_cancelled_and_nothing_stays()
    {
        if (AgentPackage.Platform is null)
        {
            return;
        }

        AgentPackage.HandlerForTests = () => new FakeRelease(Encoding.UTF8.GetBytes("agent"), "0.20.0.5");
        string? permitFile = null;
        ElevatedAgent.RunnerForTests = (_, arguments, _) =>
        {
            permitFile = arguments[arguments.ToList().IndexOf("--permit-file") + 1];
            throw new AgentElevationDeclinedException(ElevatedAgent.DeclinedText);
        };

        var result = await PermanentInstaller.InstallAsync(new Uri("https://desk.example.com"), Grant(), _folder, "Test", null, CancellationToken.None);

        Assert.Equal((false, DeskPermanentResult.Cancelled), (result.Ok, result.Reason));
        Assert.NotNull(permitFile);
        Assert.False(File.Exists(permitFile));
        Assert.Empty(Directory.GetFiles(Path.Combine(_folder, "tmp")));
    }

    [Fact]
    public async Task An_agent_that_is_too_old_or_does_not_match_its_checksum_is_never_run()
    {
        if (AgentPackage.Platform is null)
        {
            return;
        }

        var ran = false;
        ElevatedAgent.RunnerForTests = (_, _, _) =>
        {
            ran = true;
            return Task.FromResult(0);
        };

        // A release from before the permit exists.
        AgentPackage.HandlerForTests = () => new FakeRelease(Encoding.UTF8.GetBytes("agent"), "0.19.0.5");
        var old = await PermanentInstaller.InstallAsync(new Uri("https://desk.example.com"), Grant(), _folder, "Test", null, CancellationToken.None);
        Assert.False(old.Ok);
        Assert.Contains("0.19.0.5", old.Message);

        // A program that is not the one of the manifest.
        AgentPackage.HandlerForTests = () => new SwappedRelease();
        var swapped = await PermanentInstaller.InstallAsync(new Uri("https://desk.example.com"), Grant(), Path.Combine(_folder, "second"), "Test", null, CancellationToken.None);
        Assert.False(swapped.Ok);
        Assert.False(ran);
    }

    private sealed class SwappedRelease : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var name = request.RequestUri!.AbsolutePath.Split('/')[^1];
            if (name == AgentPackage.ManifestName(AgentPackage.Platform!))
            {
                var manifest = new JsonObject { ["version"] = "0.20.0.5", ["sha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("the real one"))), ["size"] = 12 };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest.ToJsonString(), Encoding.UTF8, "application/json") });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("a swapped one")) });
        }
    }

    // ---- the agent that removes itself

    [Fact]
    public async Task A_managed_agent_removes_itself_once_when_the_device_was_taken_away_and_any_other_agent_does_not()
    {
        var removals = 0;
        var managed = new DeskManagementPlugin(() => true, () =>
        {
            removals++;
            return true;
        });
        var unmanaged = new DeskManagementPlugin(() => false, () =>
        {
            removals += 100;
            return true;
        });
        var instruction = new AgentFrame { Kind = "evt", Op = DeskOps.Uninstall, Data = new JsonObject { ["reason"] = "removed" } };

        Assert.True(managed.TakesEvent(DeskOps.Uninstall));
        Assert.False(managed.TakesEvent("screen.open"));
        Assert.False(managed.Answers("screen.open"));
        await unmanaged.EventAsync(instruction, _ => Task.CompletedTask);
        Assert.Equal(0, removals);

        await managed.EventAsync(instruction, _ => Task.CompletedTask);
        await managed.EventAsync(instruction, _ => Task.CompletedTask);
        Assert.Equal(1, removals);

        // The plugin says nothing about itself in the hello (the server knows what a device like this takes).
        var plugins = new JsonArray();
        managed.Describe(plugins, new JsonObject());
        Assert.Empty(plugins);
    }

    [Fact]
    public async Task An_agent_that_could_not_start_its_removal_tries_again_with_the_next_instruction()
    {
        var starts = 0;
        var plugin = new DeskManagementPlugin(() => true, () => ++starts > 1);
        var instruction = new AgentFrame { Kind = "evt", Op = DeskOps.Uninstall, Data = new JsonObject() };

        await plugin.EventAsync(instruction, _ => Task.CompletedTask);
        await plugin.EventAsync(instruction, _ => Task.CompletedTask);
        await plugin.EventAsync(instruction, _ => Task.CompletedTask);

        Assert.Equal(2, starts);
    }

    // ---- the permit as the agent's setup trades it

    [Theory]
    [InlineData("permit_invalid", 5)]
    [InlineData("session_ended", 7)]
    [InlineData("unattended_off", 8)]
    [InlineData("too_many_devices", 8)]
    [InlineData("not_allowed", 8)]
    [InlineData("unreachable", 6)]
    public void The_servers_answer_to_the_permit_becomes_the_exit_code_of_the_setup(string error, int exit)
    {
        Assert.Equal(exit, DeskPermitClient.ExitCodeOf(new PermitOutcome(null, null, error)));
    }
}
