using Mat.Desk.Server;
using Matgate.Services;
using Xunit;

namespace Matgate.Access.Tests;

// The device sign-in of the app API (MatGate on iPhone and iPad): a short code for the person, a long one for the app, the token once.
public sealed class AppDeviceSignInTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matgate-device-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private AppDeviceStore Store() => new(new DeskJsonStore(_folder));

    [Fact]
    public void Only_MatGate_signs_in_with_a_code_and_it_gets_the_rights_of_an_app_with_connections()
    {
        Assert.Contains("matgate-ios", AppClients.DeviceSignIn);
        Assert.DoesNotContain("thixgate", AppClients.DeviceSignIn);
        Assert.DoesNotContain("thixdesk", AppClients.DeviceSignIn);
        Assert.Equal("MatGate", AppClients.Allowed["matgate-ios"]);

        // MatGate works through the session on Matgate only: its token opens no relay; ThixGate's still does.
        Assert.False(AppClients.MayRelay("matgate-ios"));
        Assert.True(AppClients.MayRelay("thixgate"));
    }

    [Fact]
    public void The_approval_page_learns_when_and_from_where_the_app_asked()
    {
        var store = Store();
        var start = store.StartDeviceSignIn("matgate-ios", "iPhone", Now, "203.0.113.9")!;
        var signIn = store.FindDeviceSignIn(start.UserCode, Now.AddSeconds(3))!;
        Assert.Equal(Now, signIn.StartedAt);
        Assert.Equal("203.0.113.9", signIn.StartAddress);
    }

    [Fact]
    public void The_app_waits_until_the_person_allows_then_gets_its_token_exactly_once()
    {
        var store = Store();
        var anna = Guid.NewGuid();
        var start = store.StartDeviceSignIn("matgate-ios", " Annas iPhone\n", Now)!;
        Assert.Matches("^[A-Z]{4}-[0-9]{4}$", start.UserCode);
        Assert.True(start.DeviceCode.Length >= 43);
        Assert.Equal(Now + AppDeviceStore.DeviceSignInLifetime, start.Expires);

        Assert.Equal(AppDeviceStore.DevicePollResult.Pending, store.PollDeviceSignIn(start.DeviceCode, Now.AddSeconds(5)).Result);

        // Typed as people type it: small letters, no dash.
        var typed = start.UserCode.Replace("-", "").ToLowerInvariant();
        var signIn = store.FindDeviceSignIn(typed, Now.AddSeconds(20));
        Assert.NotNull(signIn);
        Assert.Equal("Annas iPhone", signIn.DeviceName);
        Assert.True(store.AnswerDeviceSignIn(typed, anna, allow: true, Now.AddSeconds(21)));
        Assert.False(store.AnswerDeviceSignIn(typed, Guid.NewGuid(), allow: false, Now.AddSeconds(22)));
        Assert.Null(store.FindDeviceSignIn(typed, Now.AddSeconds(22)));

        var (result, pending) = store.PollDeviceSignIn(start.DeviceCode, Now.AddSeconds(25));
        Assert.Equal(AppDeviceStore.DevicePollResult.Allowed, result);
        Assert.Equal(anna, pending!.UserId);
        Assert.Equal("matgate-ios", pending.App);
        Assert.Equal("Annas iPhone", pending.DeviceName);

        Assert.Equal(AppDeviceStore.DevicePollResult.Expired, store.PollDeviceSignIn(start.DeviceCode, Now.AddSeconds(30)).Result);

        var issued = store.AddDevice(pending, "10.0.0.7", Now.AddSeconds(25), replaceSameName: true);
        Assert.StartsWith(AppDeviceStore.TokenPrefix, issued.Token);
        Assert.Equal(issued.Device.Id, store.FindByToken(issued.Token)?.Id);
        Assert.DoesNotContain(start.DeviceCode, File.ReadAllText(Path.Combine(_folder, "app-devices.json")));
    }

    [Fact]
    public void A_refusal_an_unknown_code_and_a_code_that_ran_out_give_no_token()
    {
        var store = Store();
        var refused = store.StartDeviceSignIn("matgate-ios", "iPad", Now)!;
        Assert.True(store.AnswerDeviceSignIn(refused.UserCode, Guid.NewGuid(), allow: false, Now));
        Assert.Equal(AppDeviceStore.DevicePollResult.Denied, store.PollDeviceSignIn(refused.DeviceCode, Now).Result);
        Assert.Equal(AppDeviceStore.DevicePollResult.Expired, store.PollDeviceSignIn(refused.DeviceCode, Now).Result);

        Assert.Equal(AppDeviceStore.DevicePollResult.Expired, store.PollDeviceSignIn("made-up", Now).Result);
        Assert.Equal(AppDeviceStore.DevicePollResult.Expired, store.PollDeviceSignIn(null, Now).Result);
        Assert.Equal(AppDeviceStore.DevicePollResult.Expired, store.PollDeviceSignIn(new string('x', 500), Now).Result);

        var late = store.StartDeviceSignIn("matgate-ios", "iPad", Now)!;
        var after = Now + AppDeviceStore.DeviceSignInLifetime;
        Assert.Null(store.FindDeviceSignIn(late.UserCode, after));
        Assert.False(store.AnswerDeviceSignIn(late.UserCode, Guid.NewGuid(), allow: true, after));
        Assert.Equal(AppDeviceStore.DevicePollResult.Expired, store.PollDeviceSignIn(late.DeviceCode, after).Result);

        // A short code alone is no long code.
        var other = store.StartDeviceSignIn("matgate-ios", "iPad", Now)!;
        Assert.Equal(AppDeviceStore.DevicePollResult.Expired, store.PollDeviceSignIn(other.UserCode, Now).Result);
    }

    [Theory]
    [InlineData("ABCD-1234", "ABCD-1234")]
    [InlineData(" abcd1234 ", "ABCD-1234")]
    [InlineData("abcd 1234", "ABCD-1234")]
    [InlineData("ABCI-1234", null)]
    [InlineData("ABCD-123", null)]
    [InlineData("1234-ABCD", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_short_code_is_read_as_people_type_it(string? typed, string? expected) =>
        Assert.Equal(expected, AppDeviceStore.NormalizeUserCode(typed));

    [Fact]
    public void Signing_in_again_under_the_same_name_replaces_the_earlier_device_but_not_those_of_others()
    {
        var store = Store();
        var anna = Guid.NewGuid();
        var ben = Guid.NewGuid();
        string SignIn(Guid user, string name)
        {
            var start = store.StartDeviceSignIn("matgate-ios", name, Now)!;
            store.AnswerDeviceSignIn(start.UserCode, user, allow: true, Now);
            return store.AddDevice(store.PollDeviceSignIn(start.DeviceCode, Now).Pending!, "", Now, replaceSameName: true).Token;
        }

        var first = SignIn(anna, "iPhone");
        var bens = SignIn(ben, "iPhone");
        var ipad = SignIn(anna, "iPad");
        var again = SignIn(anna, "iPhone");

        Assert.Null(store.FindByToken(first));
        Assert.NotNull(store.FindByToken(again));
        Assert.NotNull(store.FindByToken(ipad));
        Assert.NotNull(store.FindByToken(bens));
        Assert.Equal(2, store.ForUser(anna).Count);
    }

    [Fact]
    public void There_is_a_limit_to_sign_ins_under_way_and_those_that_ran_out_make_room()
    {
        var store = Store();
        for (var index = 0; index < AppDeviceStore.MaxDeviceSignIns; index++)
        {
            Assert.NotNull(store.StartDeviceSignIn("matgate-ios", "x", Now));
        }

        Assert.Null(store.StartDeviceSignIn("matgate-ios", "x", Now.AddMinutes(1)));
        Assert.NotNull(store.StartDeviceSignIn("matgate-ios", "x", Now + AppDeviceStore.DeviceSignInLifetime));
    }
}
