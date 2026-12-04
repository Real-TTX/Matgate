using System.Xml.Linq;
using Matgate.Models;
using Matgate.Services;
using MatPlatform;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Matgate.Platform.Tests;

public sealed class DefinitionTests
{
    private static readonly TerminalHost Machine = new("host.docker.internal", 22);

    private static IReadOnlySet<string> Sprite() =>
        MatPlatformValidator.ReadSprite(Path.Combine(AppContext.BaseDirectory, "TestData", "matui-icons.svg")).ToHashSet();

    // The description without a Terminal (no MATGATE_TERMINAL_HOST) and with one.
    private static MatApiDefinition Without(string language = "en") => MatPlatformBuilder.Build(o => MatgatePlatform.Describe(o, null), language);

    private static MatApiDefinition With(string language = "en") => MatPlatformBuilder.Build(o => MatgatePlatform.Describe(o, Machine), language);

    [Theory]
    [InlineData("de", false)]
    [InlineData("en", false)]
    [InlineData("de", true)]
    [InlineData("en", true)]
    public void The_description_is_valid_and_names_only_icons_of_MatUi(string language, bool terminal)
    {
        var definition = terminal ? With(language) : Without(language);

        Assert.Empty(MatPlatformValidator.Validate(definition, Sprite()));
        Assert.Equal("matgate", definition.App.Id);
        Assert.Equal(MatgatePlatform.Accent, definition.App.Accent);
    }

    [Fact]
    public void Without_a_terminal_host_Matgate_and_its_three_views_are_launchers_that_connect_quickly()
    {
        var contributes = Without().Contributes!;

        Assert.Equal(["matgate", "ssh", "rdp", "vnc"], contributes.Launchers.Select(launcher => launcher.Id));
        Assert.Equal(["/", "/view/ssh?quick=1", "/view/rdp?quick=1", "/view/vnc?quick=1"], contributes.Launchers.Select(launcher => launcher.Url));
        Assert.Equal(["Matgate", "SSH", "Remote Desktop", "VNC"], contributes.Launchers.Select(launcher => launcher.Label));
        // Each its own picture and colour.
        Assert.Equal(4, contributes.Launchers.Select(launcher => launcher.Icon).Distinct().Count());
        Assert.Equal(4, contributes.Launchers.Select(launcher => launcher.Accent).Distinct().Count());
        Assert.DoesNotContain(contributes.QuickActions, action => action.Launcher == Viewer.TerminalKey || action.Url == Viewer.Terminal.Path);
    }

    [Fact]
    public void With_a_terminal_host_the_Terminal_comes_first_and_opens_the_shell_at_once()
    {
        var contributes = With().Contributes!;

        Assert.Equal(["matgate", "terminal", "ssh", "rdp", "vnc"], contributes.Launchers.Select(launcher => launcher.Id));
        Assert.Equal(["/", "/view/terminal", "/view/ssh?quick=1", "/view/rdp?quick=1", "/view/vnc?quick=1"], contributes.Launchers.Select(launcher => launcher.Url));
        Assert.Equal(["Matgate", "Terminal", "SSH", "Remote Desktop", "VNC"], contributes.Launchers.Select(launcher => launcher.Label));
        Assert.Equal("/launcher/terminal.svg", contributes.Launchers[1].Icon);
        Assert.Equal(5, contributes.Launchers.Select(launcher => launcher.Icon).Distinct().Count());
        Assert.Equal(5, contributes.Launchers.Select(launcher => launcher.Accent).Distinct().Count());
    }

    [Fact]
    public void The_address_of_the_terminal_is_nowhere_in_the_description()
    {
        var definition = System.Text.Json.JsonSerializer.Serialize(With());

        Assert.DoesNotContain(Machine.Host, definition);
    }

    [Fact]
    public void The_menu_of_Matgate_connects_quickly_with_each_kind()
    {
        Assert.Equal(["/view/ssh?quick=1", "/view/rdp?quick=1", "/view/vnc?quick=1"],
            Without().Contributes!.QuickActions.Where(action => action.Launcher == "matgate").Select(action => action.Url));
        Assert.Equal(["/view/terminal", "/view/ssh?quick=1", "/view/rdp?quick=1", "/view/vnc?quick=1"],
            With().Contributes!.QuickActions.Where(action => action.Launcher == "matgate").Select(action => action.Url));
        Assert.Equal(["Terminal", "SSH", "Remote Desktop", "VNC"],
            With().Contributes!.QuickActions.Where(action => action.Launcher == "matgate").Select(action => action.Label));
    }

    [Fact]
    public void The_menu_of_each_view_has_its_saved_connections_a_new_one_and_all_of_Matgate()
    {
        var quick = With().Contributes!.QuickActions;

        foreach (var viewer in Viewer.All)
        {
            Assert.Equal([viewer.Path, viewer.Path + "?new=1", "/"], quick.Where(action => action.Launcher == viewer.Key).Select(action => action.Url));
            Assert.Equal(["Saved connections", "New saved connection", "All of Matgate"], quick.Where(action => action.Launcher == viewer.Key).Select(action => action.Label));
        }

        Assert.Equal(["/view/ssh?quick=1", "/"], quick.Where(action => action.Launcher == Viewer.TerminalKey).Select(action => action.Url));
    }

    [Fact]
    public void The_page_of_the_app_opens_what_the_icons_open()
    {
        var urls = With().Actions?.Select(action => action.Url).ToList() ?? [];

        Assert.Equal(["/", "/view/terminal", "/view/ssh?quick=1", "/view/rdp?quick=1", "/view/vnc?quick=1", "/admin"], urls);
    }

    [Fact]
    public void The_tile_of_the_home_screen_is_for_administrators_and_reads_values_that_exist()
    {
        var definition = Without();
        var widget = Assert.Single(definition.Contributes!.Widgets);

        Assert.Equal(MatAudience.Admin, widget.Audience);
        Assert.All(widget.Items, key => Assert.Contains(definition.State, item => item.Key == key));
    }

    [Fact]
    public void Its_roles_are_the_administrator_first_and_the_user()
    {
        var roles = Without().Roles ?? [];

        Assert.Equal([ExternalIdentity.AdminRole, ExternalIdentity.UserRole], roles.Select(role => role.Key));
    }

    [Fact]
    public void It_consumes_the_sign_in_of_MatIdentity_without_needing_it()
    {
        var consumes = Assert.Single(Without().Consumes);

        Assert.Equal(MatCapabilities.IdentityOidc, consumes.Capability);
        Assert.True(consumes.Optional);
    }
}

public sealed class ViewerTests
{
    [Theory]
    [InlineData("ssh", ServerProtocol.Ssh, "/view/ssh")]
    [InlineData("RDP", ServerProtocol.Rdp, "/view/rdp")]
    [InlineData("vnc", ServerProtocol.Vnc, "/view/vnc")]
    public void A_view_is_found_by_its_key_in_any_case(string key, ServerProtocol protocol, string path)
    {
        var viewer = Viewer.Find(key, withTerminal: false);

        Assert.NotNull(viewer);
        Assert.Equal(protocol, viewer.Protocol);
        Assert.Equal(path, viewer.Path);
        Assert.Equal(path + "?quick=1", viewer.LaunchPath);
        Assert.Equal(key.ToLowerInvariant(), viewer.QuickProtocol);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sftp")]
    [InlineData("../ssh")]
    [InlineData("terminal")]
    public void Anything_else_is_no_view(string? key) => Assert.Null(Viewer.Find(key, withTerminal: false));

    [Fact]
    public void The_Terminal_is_a_view_only_where_there_is_one_and_an_SSH_view_that_connects_by_itself()
    {
        var terminal = Viewer.Find("Terminal", withTerminal: true);

        Assert.Same(Viewer.Terminal, terminal);
        Assert.True(terminal!.IsTerminal);
        Assert.Equal(ServerProtocol.Ssh, terminal.Protocol);
        Assert.Equal("ssh", terminal.QuickProtocol);
        Assert.Equal("/view/terminal", terminal.LaunchPath);
        Assert.DoesNotContain(Viewer.Terminal, Viewer.All);
    }

    [Fact]
    public void Each_picture_is_an_svg_of_its_own()
    {
        var pictures = Viewer.All.Append(Viewer.Terminal).Select(viewer => viewer.Icon()).ToList();

        Assert.All(pictures, picture => Assert.Equal("svg", XDocument.Parse(picture).Root!.Name.LocalName));
        Assert.Equal(pictures.Count, pictures.Distinct().Count());
    }

    [Fact]
    public void The_names_follow_the_language()
    {
        Assert.Equal("Remotedesktop", Viewer.RemoteDesktop.Name(german: true));
        Assert.Equal("Remote Desktop", Viewer.RemoteDesktop.Name(german: false));
        Assert.Equal("SSH", Viewer.Ssh.Name(german: true));
        Assert.Equal("Terminal", Viewer.Terminal.Name(german: true));
    }
}

// The machine of the Terminal (MATGATE_TERMINAL_HOST, MATGATE_TERMINAL_PORT): only from the configuration, one connection per user.
public sealed class TerminalHostTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("host; rm -rf /")]
    [InlineData("ssh://host")]
    [InlineData("host name")]
    public void Without_an_address_there_is_no_terminal(string? host) => Assert.Null(TerminalHost.From(host, null));

    [Theory]
    [InlineData("host.docker.internal", null, 22)]
    [InlineData(" 192.168.1.10 ", "", 22)]
    [InlineData("nas", "2222", 2222)]
    [InlineData("fd00::1", "0", 22)]
    [InlineData("nas", "70000", 22)]
    [InlineData("nas", "abc", 22)]
    public void The_port_is_22_unless_one_is_given(string host, string? port, int expected)
    {
        var terminal = TerminalHost.From(host, port);

        Assert.NotNull(terminal);
        Assert.Equal(host.Trim(), terminal.Host);
        Assert.Equal(expected, terminal.Port);
    }

    [Fact]
    public void Each_user_has_one_connection_that_keeps_its_id()
    {
        var first = new MatgateUser { UserName = "one" };
        var second = new MatgateUser { UserName = "two" };

        Assert.Equal(TerminalHost.IdFor(first.Id), TerminalHost.IdFor(first.Id));
        Assert.NotEqual(TerminalHost.IdFor(first.Id), TerminalHost.IdFor(second.Id));
        Assert.NotEqual(first.Id, TerminalHost.IdFor(first.Id));
    }

    [Fact]
    public void The_connection_is_the_users_own_SSH_to_the_machine_with_no_login_stored()
    {
        var user = new MatgateUser { UserName = "one" };
        var server = new TerminalHost("host.docker.internal", 2200).ServerFor(user, german: false);

        Assert.Equal(TerminalHost.IdFor(user.Id), server.Id);
        Assert.Equal("Terminal", server.Name);
        Assert.Equal(ServerProtocol.Ssh, server.Protocol);
        Assert.Equal(("host.docker.internal", 2200), (server.Host, server.Port));
        Assert.Equal(user.Id, server.OwnerUserId);
        Assert.True(server.IsEnabled);
        Assert.Equal("", server.UserName);
        Assert.Equal("", server.Password);
        // Matgate's own SSH, which asks "login as:" and the password in the terminal.
        Assert.Equal("matgate", server.EffectiveEngine(displayEngineAvailable: false, guacamoleAvailable: true));
        Assert.True(AccessResolver.Level(user, server) >= AccessLevel.ReadOnly);
    }

    [Fact]
    public void It_needs_the_right_to_connect_quickly()
    {
        Assert.True(TerminalHost.MayOpen(new MatgateUser { IsAdmin = true }));
        Assert.True(TerminalHost.MayOpen(new MatgateUser { CanQuickConnect = true }));
        Assert.False(TerminalHost.MayOpen(new MatgateUser()));
    }
}


// MatIdentity's role in Matgate, followed at every sign-in when it sends one.
public sealed class RoleTests
{
    private static MatgateUser User(bool admin, bool enabled = true) => new() { IsAdmin = admin, IsEnabled = enabled, UserName = Guid.NewGuid().ToString("N") };

    [Fact]
    public void Without_a_role_the_user_keeps_what_it_had()
    {
        var admin = User(admin: true);
        var user = User(admin: false);

        Assert.True(SingleSignOn.AdminAfterSignIn(admin, "", [admin, user]));
        Assert.False(SingleSignOn.AdminAfterSignIn(user, "", [admin, user]));
    }

    [Fact]
    public void The_role_admin_makes_an_administrator()
    {
        var user = User(admin: false);

        Assert.True(SingleSignOn.AdminAfterSignIn(user, ExternalIdentity.AdminRole, [user]));
    }

    [Fact]
    public void Another_role_takes_the_administration_away()
    {
        var first = User(admin: true);
        var second = User(admin: true);

        Assert.False(SingleSignOn.AdminAfterSignIn(first, ExternalIdentity.UserRole, [first, second]));
    }

    [Fact]
    public void But_never_from_the_last_enabled_administrator()
    {
        var last = User(admin: true);
        var disabled = User(admin: true, enabled: false);

        Assert.True(SingleSignOn.AdminAfterSignIn(last, ExternalIdentity.UserRole, [last, disabled, User(admin: false)]));
    }

    [Fact]
    public void A_role_counts_only_when_a_shell_bound_MatIdentity()
    {
        // MatIdentity set up by hand: whatever role it hands out by default, the rights come from Matgate's groups.
        var user = User(admin: false);

        Assert.False(SingleSignOn.AdminAfterSignIn(user, ExternalIdentity.AdminRole, [user], followRole: false));
    }

    [Fact]
    public void A_role_Matgate_does_not_name_changes_nothing()
    {
        var admin = User(admin: true);
        var other = User(admin: true);

        Assert.True(SingleSignOn.AdminAfterSignIn(admin, "verwalter", [admin, other]));
        Assert.False(SingleSignOn.AdminAfterSignIn(User(admin: false), "owner", [admin]));
    }

    [Fact]
    public void Only_MatIdentity_names_a_role()
    {
        var claims = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
        [
            new System.Security.Claims.Claim("sub", "person-1"),
            new System.Security.Claims.Claim("role", "Admin"),
        ], "test"));

        Assert.Equal("admin", SingleSignOn.Read(SsoProvider.MatIdentity, claims)!.Role);
        Assert.Equal("", SingleSignOn.Read(SsoProvider.Entra, claims)!.Role);
    }
}

// MatIdentity set by a shell (MatOS binds identity.oidc and hands Matgate MATIDENTITY_*): the variables hold, what the administration
// saved stays saved and holds again once they are gone.
public sealed class SsoBindingTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "matgate-platform-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private SsoSettingsService Service(params (string Key, string Value)[] variables)
    {
        var values = new Dictionary<string, string?>
        {
            ["Matgate:DataDirectory"] = _data,
            ["Matgate:SecretKey"] = "platform-tests-only-key",
        };
        foreach (var (key, value) in variables)
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var protector = new SecretProtector(configuration, NullLogger<SecretProtector>.Instance);
        var store = new JsonDataStore(configuration, new TestEnvironment(_data), NullLogger<JsonDataStore>.Instance, protector);
        var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        return new SsoSettingsService(store, configuration, protector, services);
    }

    private static readonly (string, string)[] Binding =
    [
        ("MATIDENTITY_AUTHORITY", "http://id.matos.test"),
        ("MATIDENTITY_CLIENT_ID", "matgate"),
        ("MATIDENTITY_CLIENT_SECRET", "bound-secret"),
        ("MATIDENTITY_INTERNAL_URL", "http://matidentity:2300"),
    ];

    [Fact]
    public void Without_the_variables_the_administration_decides()
    {
        var own = Service();
        own.Save(new SsoConfig { MatIdentityEnabled = true, MatIdentityAuthority = "https://id.own.test", MatIdentityClientId = "own" });

        Assert.False(own.MatIdentityFixed);
        Assert.Equal("https://id.own.test/", own.Current.Find(SsoProvider.MatIdentity)!.Authority);
    }

    [Fact]
    public void The_variables_of_a_shell_win_over_what_was_saved()
    {
        Service().Save(new SsoConfig { MatIdentityEnabled = true, MatIdentityAuthority = "https://id.own.test", MatIdentityClientId = "own", MatIdentityClientSecret = "own-secret" });

        var bound = Service(Binding);
        var provider = bound.Current.Find(SsoProvider.MatIdentity)!;

        Assert.True(bound.MatIdentityFixed);
        Assert.Equal("http://id.matos.test/", provider.Authority);
        Assert.Equal("matgate", provider.ClientId);
        Assert.Equal("bound-secret", provider.ClientSecret);
        Assert.Equal("http://matidentity:2300", provider.InternalUrl);
        // What the administration saved is still there, untouched.
        var stored = bound.Stored();
        Assert.Equal("https://id.own.test", stored.MatIdentityAuthority);
        Assert.Equal("own-secret", stored.MatIdentityClientSecret);
    }

    [Fact]
    public void A_save_while_bound_keeps_the_binding_in_force_and_the_rest_of_the_page()
    {
        var bound = Service(Binding);
        bound.Save(new SsoConfig { SsoOnly = true });

        Assert.Equal("http://id.matos.test/", bound.Current.Find(SsoProvider.MatIdentity)!.Authority);
        Assert.True(bound.Current.SsoOnly);
        // Nothing of the binding went into the file: without the variables, MatIdentity is off again.
        Assert.Null(Service().Current.Find(SsoProvider.MatIdentity));
    }

    [Fact]
    public void Without_a_file_nothing_is_stored_for_MatIdentity()
    {
        var bound = Service(Binding);

        Assert.False(bound.Stored().MatIdentityEnabled);
        Assert.Equal("", bound.Stored().MatIdentityAuthority);
    }

    [Fact]
    public void An_address_alone_is_no_binding()
    {
        Assert.False(Service(("MATIDENTITY_AUTHORITY", "http://id.matos.test")).MatIdentityFixed);
    }

    private sealed class TestEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";

        public string ApplicationName { get; set; } = "Matgate";

        public string ContentRootPath { get; set; } = root;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

// The values of the tiles and what a view lists.
public sealed class ValuesTests
{
    private static ServerEndpoint Server(ServerProtocol protocol, string name, bool enabled = true, string folder = "", Guid? owner = null) =>
        new() { Protocol = protocol, Name = name, IsEnabled = enabled, FolderName = folder, OwnerUserId = owner };

    [Fact]
    public void The_tiles_count_enabled_connections_by_kind_without_tunnels()
    {
        var state = MatgatePlatform.State(
            [
                Server(ServerProtocol.Ssh, "a"), Server(ServerProtocol.Ssh, "b"), Server(ServerProtocol.Ssh, "off", enabled: false),
                Server(ServerProtocol.Rdp, "c"), Server(ServerProtocol.Vnc, "d"), Server(ServerProtocol.Sftp, "e"), Server(ServerProtocol.WireGuard, "tunnel"),
            ],
            [new MatgateUser { IsEnabled = true }, new MatgateUser { IsEnabled = false }],
            screens: 3);

        Assert.Equal(5, state["connections"].Value);
        Assert.Equal(2, state["sshConnections"].Value);
        Assert.Equal(1, state["rdpConnections"].Value);
        Assert.Equal(1, state["vncConnections"].Value);
        Assert.Equal(1, state["users"].Value);
        Assert.Equal(3, state["screens"].Value);
    }

    [Fact]
    public void A_view_lists_only_its_kind_enabled_and_open_to_the_user_in_the_order_of_the_start_page()
    {
        var mine = Guid.NewGuid();
        var servers = new[]
        {
            Server(ServerProtocol.Ssh, "zeta", folder: "Lab"),
            Server(ServerProtocol.Ssh, "own", owner: mine),
            Server(ServerProtocol.Ssh, "alpha", folder: "Lab"),
            Server(ServerProtocol.Ssh, "hidden"),
            Server(ServerProtocol.Ssh, "off", enabled: false),
            Server(ServerProtocol.Rdp, "desktop"),
            Server(ServerProtocol.Sftp, "files"),
        };

        var listed = Viewer.Ssh.Select(servers, server => server.Name != "hidden");

        Assert.Equal(["alpha", "zeta", "own"], listed.Select(server => server.Name));
        Assert.Equal(["desktop"], Viewer.RemoteDesktop.Select(servers, _ => true).Select(server => server.Name));
        Assert.Empty(Viewer.Vnc.Select(servers, _ => true));
    }
}

// Sessions that came from MatIdentity: twelve hours at most, ended by its back-channel logout, kept across a restart.
public sealed class SsoSessionTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "matgate-sso-sessions-" + Guid.NewGuid().ToString("N"));
    private readonly MovableTime _time = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private SsoSessions Sessions()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matgate:DataDirectory"] = _data }).Build();
        var protector = new SecretProtector(configuration, NullLogger<SecretProtector>.Instance);
        var store = new JsonDataStore(configuration, new FixedEnvironment(_data), NullLogger<JsonDataStore>.Instance, protector);
        return new SsoSessions(store, NullLogger<SsoSessions>.Instance, _time);
    }

    private static System.Security.Claims.ClaimsPrincipal Cookie(IEnumerable<System.Security.Claims.Claim> claims) =>
        new(new System.Security.Claims.ClaimsIdentity(claims, "test"));

    [Fact]
    public void A_password_session_is_none_of_its_business()
    {
        Assert.True(Sessions().Holds(Cookie([new System.Security.Claims.Claim("sub", "x")])));
    }

    [Fact]
    public void A_session_from_MatIdentity_holds_for_twelve_hours_and_not_longer()
    {
        var sessions = Sessions();
        var cookie = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", Guid.Empty, capped: true));

        _time.Advance(SsoSessions.Lifetime - TimeSpan.FromMinutes(1));
        Assert.True(sessions.Holds(cookie));
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(sessions.Holds(cookie));
    }

    [Fact]
    public void MatIdentity_ends_one_session_by_its_sid()
    {
        var sessions = Sessions();
        var ended = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", Guid.Empty, capped: true));
        var other = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-2", Guid.Empty, capped: true));

        sessions.End(SsoProvider.MatIdentity, "person-1", "sid-1");

        Assert.False(sessions.Holds(ended));
        Assert.True(sessions.Holds(other));
    }

    [Fact]
    public void MatIdentity_ends_every_session_of_a_person_by_the_subject_alone_but_not_a_later_one()
    {
        var sessions = Sessions();
        var before = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", Guid.Empty, capped: true));
        var someoneElse = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-2", "sid-9", Guid.Empty, capped: true));

        _time.Advance(TimeSpan.FromSeconds(5));
        sessions.End(SsoProvider.MatIdentity, "person-1", null);
        _time.Advance(TimeSpan.FromSeconds(5));
        var after = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-3", Guid.Empty, capped: true));

        Assert.False(sessions.Holds(before));
        Assert.True(sessions.Holds(someoneElse));
        Assert.True(sessions.Holds(after));
    }

    [Fact]
    public void What_was_ended_stays_ended_after_a_restart()
    {
        var cookie = Cookie(Sessions().ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", Guid.Empty, capped: true));
        Sessions().End(SsoProvider.MatIdentity, "person-1", "sid-1");

        Assert.False(Sessions().Holds(cookie));
    }

    [Fact]
    public void A_cookie_that_says_a_service_but_not_when_holds_nothing()
    {
        Assert.False(Sessions().Holds(Cookie([new System.Security.Claims.Claim(SsoSessions.ProviderClaim, SsoProvider.MatIdentity)])));
    }

    [Fact]
    public void A_service_set_up_by_hand_keeps_the_cookies_own_time_but_MatIdentity_can_still_end_it()
    {
        var sessions = Sessions();
        var cookie = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", Guid.Empty, capped: false));

        _time.Advance(TimeSpan.FromDays(3));
        Assert.True(sessions.Holds(cookie));
        sessions.End(SsoProvider.MatIdentity, "person-1", "sid-1");
        Assert.False(sessions.Holds(cookie));
    }

    [Fact]
    public void An_ended_session_closes_its_live_connections_and_names_its_user()
    {
        var sessions = Sessions();
        var user = Guid.NewGuid();
        var ended = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", user, capped: true));
        var other = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-2", user, capped: true));
        var closed = new List<string>();
        using var first = sessions.Track(ended, user, () => closed.Add("first"));
        using var second = sessions.Track(other, user, () => closed.Add("second"));

        var users = sessions.End(SsoProvider.MatIdentity, "person-1", "sid-1");

        Assert.Equal(["first"], closed);
        Assert.Equal([user], users);
    }

    [Fact]
    public void A_live_connection_of_every_session_of_a_person_closes_when_the_person_is_signed_out_everywhere()
    {
        var sessions = Sessions();
        var closed = 0;
        using var first = sessions.Track(Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", Guid.NewGuid(), capped: false)), Guid.NewGuid(), () => closed++);
        using var second = sessions.Track(Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-2", Guid.NewGuid(), capped: true)), Guid.NewGuid(), () => closed++);
        using var stranger = sessions.Track(Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-2", "sid-3", Guid.NewGuid(), capped: true)), Guid.NewGuid(), () => closed += 100);

        _time.Advance(TimeSpan.FromSeconds(2));
        sessions.End(SsoProvider.MatIdentity, "person-1", null);

        Assert.Equal(2, closed);
    }

    [Fact]
    public void A_connection_of_a_capped_session_past_its_time_is_closed_at_once()
    {
        var sessions = Sessions();
        var cookie = Cookie(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", Guid.Empty, capped: true));
        _time.Advance(SsoSessions.Lifetime + TimeSpan.FromMinutes(1));
        var closed = false;

        using var tracked = sessions.Track(cookie, Guid.Empty, () => closed = true);

        Assert.True(closed);
    }

    [Fact]
    public void A_connection_of_a_password_session_is_left_alone()
    {
        var sessions = Sessions();
        var closed = false;
        using var tracked = sessions.Track(Cookie([new System.Security.Claims.Claim("sub", "x")]), Guid.Empty, () => closed = true);

        sessions.End(SsoProvider.MatIdentity, "x", null);

        Assert.False(closed);
    }

    private sealed class MovableTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class FixedEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";

        public string ApplicationName { get; set; } = "Matgate";

        public string ContentRootPath { get; set; } = root;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

// What a back-channel logout takes along: exactly the session or person it names, also after a restart.
public sealed class EndedByTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "matgate-ended-by-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private SsoSessions Sessions()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matgate:DataDirectory"] = _data }).Build();
        var protector = new SecretProtector(configuration, NullLogger<SecretProtector>.Instance);
        var store = new JsonDataStore(configuration, new Environment(_data), NullLogger<JsonDataStore>.Instance, protector);
        return new SsoSessions(store, NullLogger<SsoSessions>.Instance);
    }

    [Fact]
    public void Something_left_running_ends_with_its_own_session_and_its_own_person_only()
    {
        var origin = new SsoSessions.Origin(SsoProvider.MatIdentity, "person-1", "sid-1");

        Assert.True(origin.EndedBy(SsoProvider.MatIdentity, "person-1", "sid-1"));
        Assert.True(origin.EndedBy(SsoProvider.MatIdentity, null, "sid-1"));
        Assert.False(origin.EndedBy(SsoProvider.MatIdentity, "person-1", "sid-2"));
        Assert.True(origin.EndedBy(SsoProvider.MatIdentity, "person-1", null));
        Assert.False(origin.EndedBy(SsoProvider.MatIdentity, "person-2", null));
        Assert.False(origin.EndedBy(SsoProvider.Entra, "person-1", "sid-1"));
    }

    [Fact]
    public void A_password_session_has_no_origin()
    {
        Assert.Null(SsoSessions.OriginOf(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("sub", "x")], "test"))));
    }

    [Fact]
    public void A_logout_by_sid_names_the_user_also_after_a_restart()
    {
        var user = Guid.NewGuid();
        _ = Sessions().ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", user, capped: true).ToList();

        Assert.Equal([user], Sessions().End(SsoProvider.MatIdentity, "person-1", "sid-1"));
    }

    [Fact]
    public void A_connection_that_comes_after_the_end_is_closed_at_once()
    {
        var sessions = Sessions();
        var cookie = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(sessions.ClaimsFor(SsoProvider.MatIdentity, "person-1", "sid-1", Guid.Empty, capped: false), "test"));
        sessions.End(SsoProvider.MatIdentity, "person-1", "sid-1");
        var closed = false;

        using var tracked = sessions.Track(cookie, Guid.Empty, () => closed = true);

        Assert.True(closed);
    }

    private sealed class Environment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";

        public string ApplicationName { get; set; } = "Matgate";

        public string ContentRootPath { get; set; } = root;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

// A website under a host name of its own opened by a capped sign-in session ends with that session - unless a session without such
// an end uses it as well (the site is the user's).
public sealed class WebsiteLimitTests
{
    private static (WebsiteSiteService Sites, WebsiteSiteService.Site Site) Opened()
    {
        var sites = new WebsiteSiteService(NullLogger<WebsiteSiteService>.Instance);
        var server = new ServerEndpoint { Protocol = ServerProtocol.Website, Name = "router", WebsiteUrl = "http://192.0.2.1/" };
        return (sites, sites.Open(Guid.NewGuid(), server));
    }

    [Fact]
    public void A_site_of_a_capped_session_goes_at_its_end()
    {
        var (sites, site) = Opened();
        site.LimitTo(DateTimeOffset.UtcNow.AddSeconds(-1));

        Assert.False(sites.TryGet(site.Label, out _));
    }

    [Fact]
    public void Before_its_end_it_is_there()
    {
        var (sites, site) = Opened();
        site.LimitTo(DateTimeOffset.UtcNow.AddHours(1));

        Assert.True(sites.TryGet(site.Label, out var found));
        Assert.Same(site, found);
    }

    [Fact]
    public void A_session_without_an_end_keeps_it_open()
    {
        var (sites, site) = Opened();
        site.LimitTo(null);
        site.LimitTo(DateTimeOffset.UtcNow.AddSeconds(-1));

        Assert.True(sites.TryGet(site.Label, out _));
    }

    [Fact]
    public void The_later_end_of_two_capped_sessions_counts()
    {
        var (sites, site) = Opened();
        site.LimitTo(DateTimeOffset.UtcNow.AddSeconds(-1));
        site.LimitTo(DateTimeOffset.UtcNow.AddHours(1));

        Assert.True(sites.TryGet(site.Label, out _));
    }
}
