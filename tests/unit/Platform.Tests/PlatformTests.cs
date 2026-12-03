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
    private static IReadOnlySet<string> Sprite() =>
        MatPlatformValidator.ReadSprite(Path.Combine(AppContext.BaseDirectory, "TestData", "matui-icons.svg")).ToHashSet();

    [Theory]
    [InlineData("de")]
    [InlineData("en")]
    public void The_description_is_valid_and_names_only_icons_of_MatUi(string language)
    {
        var definition = MatPlatformBuilder.Build(MatgatePlatform.Describe, language);

        Assert.Empty(MatPlatformValidator.Validate(definition, Sprite()));
        Assert.Equal("matgate", definition.App.Id);
        Assert.Equal(MatgatePlatform.Accent, definition.App.Accent);
    }

    [Fact]
    public void Matgate_and_its_three_views_are_launchers_of_their_own()
    {
        var contributes = MatPlatformBuilder.Build(MatgatePlatform.Describe, "en").Contributes!;

        Assert.Equal(["matgate", "ssh", "rdp", "vnc"], contributes.Launchers.Select(launcher => launcher.Id));
        Assert.Equal(["/", "/view/ssh", "/view/rdp", "/view/vnc"], contributes.Launchers.Select(launcher => launcher.Url));
        Assert.Equal(["Matgate", "Terminal", "Remote Desktop", "VNC"], contributes.Launchers.Select(launcher => launcher.Label));
        // Each its own picture and colour.
        Assert.Equal(4, contributes.Launchers.Select(launcher => launcher.Icon).Distinct().Count());
        Assert.Equal(4, contributes.Launchers.Select(launcher => launcher.Accent).Distinct().Count());
    }

    [Fact]
    public void The_menu_of_each_view_starts_a_new_connection_of_its_kind_in_the_view()
    {
        var quick = MatPlatformBuilder.Build(MatgatePlatform.Describe, "en").Contributes!.QuickActions;

        foreach (var viewer in Viewer.All)
        {
            Assert.Contains(quick, action => action.Launcher == viewer.Key && action.Url == viewer.Path + "?new=1");
        }
    }

    [Fact]
    public void The_tile_of_the_home_screen_is_for_administrators_and_reads_values_that_exist()
    {
        var definition = MatPlatformBuilder.Build(MatgatePlatform.Describe, "en");
        var widget = Assert.Single(definition.Contributes!.Widgets);

        Assert.Equal(MatAudience.Admin, widget.Audience);
        Assert.All(widget.Items, key => Assert.Contains(definition.State, item => item.Key == key));
    }

    [Fact]
    public void Its_roles_are_the_administrator_first_and_the_user()
    {
        var roles = MatPlatformBuilder.Build(MatgatePlatform.Describe, "en").Roles ?? [];

        Assert.Equal([ExternalIdentity.AdminRole, ExternalIdentity.UserRole], roles.Select(role => role.Key));
    }

    [Fact]
    public void It_consumes_the_sign_in_of_MatIdentity_without_needing_it()
    {
        var consumes = Assert.Single(MatPlatformBuilder.Build(MatgatePlatform.Describe, "en").Consumes);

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
        var viewer = Viewer.Find(key);

        Assert.NotNull(viewer);
        Assert.Equal(protocol, viewer.Protocol);
        Assert.Equal(path, viewer.Path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sftp")]
    [InlineData("../ssh")]
    public void Anything_else_is_no_view(string? key) => Assert.Null(Viewer.Find(key));

    [Fact]
    public void Each_picture_is_an_svg_of_its_own()
    {
        var pictures = Viewer.All.Select(viewer => viewer.Icon()).ToList();

        Assert.All(pictures, picture => Assert.Equal("svg", XDocument.Parse(picture).Root!.Name.LocalName));
        Assert.Equal(pictures.Count, pictures.Distinct().Count());
    }

    [Fact]
    public void The_names_follow_the_language()
    {
        Assert.Equal("Remotedesktop", Viewer.RemoteDesktop.Name(german: true));
        Assert.Equal("Remote Desktop", Viewer.RemoteDesktop.Name(german: false));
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
