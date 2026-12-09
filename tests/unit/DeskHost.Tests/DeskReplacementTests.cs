using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Matgate.Agent.Install;
using Xunit;

namespace Matgate.DeskHost.Tests;

// Step 11 B: a device that is set up on a PC already is not replaced behind the person's back (another supporter, another server, ThixDesk's own access), and the notice for a viewed device does
// not depend on a tray that somebody ended.
public sealed class DeskReplacementTests
{
    private static readonly Uri Server = new("https://matgate.example.com/");

    private static readonly InstalledDesk Quick = new("https://matgate.example.com", DeviceOrigins.QuickDesk, "Anna Meier", "Matgate");

    [Fact]
    public void The_same_device_set_up_once_more_is_no_replacement()
    {
        Assert.False(DeskReplacement.Replaces(Quick, Server, DeviceOrigins.QuickDesk, "anna meier"));
        Assert.False(DeskReplacement.Replaces(new InstalledDesk("https://matgate.example.com", "", "", ""), Server, DeviceOrigins.ThixDesk, ""));
        Assert.False(DeskReplacement.Replaces(new InstalledDesk("https://matgate.example.com", DeviceOrigins.ThixDesk, null, null), Server, null, null));
    }

    [Theory]
    [InlineData("https://other.example.com", DeviceOrigins.QuickDesk, "Anna Meier")]
    [InlineData("https://matgate.example.com", DeviceOrigins.QuickDesk, "Bernd Support")]
    [InlineData("https://matgate.example.com", DeviceOrigins.ThixDesk, "")]
    [InlineData("https://matgate.example.com:8443", DeviceOrigins.QuickDesk, "Anna Meier")]
    public void Another_supporter_server_or_kind_is_a_replacement(string server, string origin, string supporter)
    {
        Assert.True(DeskReplacement.Replaces(Quick, new Uri(server), origin, supporter));
    }

    [Fact]
    public void ThixDesks_own_access_replaced_by_a_quickdesk_device_or_the_other_way_round_is_a_replacement()
    {
        var own = new InstalledDesk("https://matgate.example.com", "", "", "");
        Assert.True(DeskReplacement.Replaces(own, Server, DeviceOrigins.QuickDesk, "Anna Meier"));
        Assert.True(DeskReplacement.Replaces(Quick, Server, DeviceOrigins.ThixDesk, ""));
    }

    [Fact]
    public void A_device_that_cannot_say_where_it_connects_to_counts_as_another()
    {
        Assert.True(DeskReplacement.Replaces(new InstalledDesk(null, DeviceOrigins.QuickDesk, "Anna Meier", "Matgate"), Server, DeviceOrigins.QuickDesk, "Anna Meier"));
    }

    [Theory]
    [InlineData("Anna Meier", "Matgate", "Anna Meier (Matgate)")]
    [InlineData(" Anna ", null, "Anna")]
    [InlineData("", "Matgate", "Matgate")]
    [InlineData(null, null, "eine bestehende Fernwartung")]
    public void The_person_is_told_who_is_replaced(string? supporter, string? server, string expected)
    {
        Assert.Equal(expected, DeskReplacement.Describe(supporter, server));
    }

    [Fact]
    public void The_setup_gets_replace_only_when_the_person_was_told_and_a_refusal_has_words()
    {
        var without = PermanentInstaller.SetupArguments(Server, "KUNDE-PC", "x.permit", "Anna Meier", "Matgate");
        var with = PermanentInstaller.SetupArguments(Server, "KUNDE-PC", "x.permit", "Anna Meier", "Matgate", replace: true);
        Assert.DoesNotContain("--replace", without);
        Assert.Equal("--replace", with[^1]);
        Assert.Equal(without, with.Take(without.Count));

        var result = PermanentInstaller.ResultOf(ElevatedAgent.SetupWouldReplace);
        Assert.False(result.Ok);
        Assert.Equal(DeskPermanentResult.InstallFailed, result.Reason);
        Assert.Contains("andere Fernwartung", result.Message);
    }

    private static DeskPermanentHost Host(Func<string?>? replaces, List<DeskPermanentRequest> asked, List<DeskPermanentGrant> granted, TaskCompletionSource<bool> answer) =>
        new(
            request =>
            {
                asked.Add(request);
                return answer.Task;
            },
            (grant, _) =>
            {
                granted.Add(grant);
                return Task.FromResult(new DeskPermanentResult(true));
            },
            session => session == "s1",
            replaces);

    private static async Task OfferAsync(DeskPermanentHost host, TaskCompletionSource<bool> answer)
    {
        var sent = new List<AgentFrame>();
        Task Send(AgentFrame frame)
        {
            lock (sent)
            {
                sent.Add(frame);
            }

            return Task.CompletedTask;
        }

        await host.EventAsync(new AgentFrame { Kind = "evt", Op = DeskOps.OfferPermanent, Data = new JsonObject { ["session"] = "s1", ["offer"] = "o1", ["supporter"] = "Bernd Support", ["server"] = "Matgate" } }, Send);
        await Until(() => host.Step == DeskPermanentStep.Asking);
        answer.SetResult(true);
        await Until(() =>
        {
            lock (sent)
            {
                return sent.Any(frame => frame.Op == DeskOps.PermanentReply);
            }
        });
        await host.EventAsync(new AgentFrame
        {
            Kind = "evt",
            Op = DeskOps.Permit,
            Data = new JsonObject { ["session"] = "s1", ["offer"] = "o1", ["permit"] = DeskApi.PermitPrefix + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", ["expiresIn"] = 600 },
        }, Send);
        await Until(() => host.Step == DeskPermanentStep.Done);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not come true.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task The_question_names_what_is_replaced_and_the_installer_is_told_the_person_knew()
    {
        var asked = new List<DeskPermanentRequest>();
        var granted = new List<DeskPermanentGrant>();
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = Host(() => "Anna Meier (Matgate)", asked, granted, answer);

        await OfferAsync(host, answer);

        Assert.Equal("Anna Meier (Matgate)", Assert.Single(asked).Replaces);
        Assert.Equal("Anna Meier (Matgate)", Assert.Single(granted).Replaces);
    }

    [Fact]
    public async Task Without_another_device_the_question_says_nothing_of_a_replacement_and_a_failing_look_is_no_reason_to_withhold_it()
    {
        foreach (var look in new Func<string?>[] { () => null, () => throw new InvalidOperationException("pipe") })
        {
            var asked = new List<DeskPermanentRequest>();
            var granted = new List<DeskPermanentGrant>();
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = Host(look, asked, granted, answer);

            await OfferAsync(host, answer);

            Assert.Null(Assert.Single(asked).Replaces);
            Assert.Null(Assert.Single(granted).Replaces);
        }
    }

    [Fact]
    public void A_tray_that_was_ended_is_started_again_while_a_device_is_looked_at_and_not_before_it_had_time_to_come_up()
    {
        var keeper = new DeskNoticeKeeper(TimeSpan.FromSeconds(20));
        var started = 0;
        var now = new DateTime(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc);

        // Nobody looks: nothing is started, whether a tray answers or not.
        Assert.False(keeper.Check(false, () => false, () => started++, now));
        // A tray answers: nothing to do.
        Assert.False(keeper.Check(true, () => true, () => started++, now));
        Assert.Equal(0, started);

        // Looked at and no tray: one is started - and not a second one while it comes up.
        Assert.True(keeper.Check(true, () => false, () => started++, now));
        Assert.False(keeper.Check(true, () => false, () => started++, now.AddSeconds(3)));
        Assert.False(keeper.Check(true, () => false, () => started++, now.AddSeconds(19)));
        Assert.Equal(1, started);

        // It was ended again (the supporter killed it): after the pause the next one is started.
        Assert.True(keeper.Check(true, () => false, () => started++, now.AddSeconds(21)));
        Assert.Equal(2, started);
    }
}
