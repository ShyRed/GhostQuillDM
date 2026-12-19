using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace GhostQuillDM.Tests;

public sealed class AccountTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task First_user_becomes_an_active_admin()
    {
        var (_, me) = await _app.Admin();

        Assert.True(me.IsAdmin);
        Assert.Equal("active", me.Status);
        Assert.Equal("de", me.UiLanguage);
    }

    [Fact]
    public async Task Later_users_wait_for_an_admin_to_unlock_them()
    {
        var (admin, _) = await _app.Admin();
        var player = _app.Browser();

        var me = await player.RegisterOk("mira");
        Assert.False(me.IsAdmin);
        Assert.Equal("pending", me.Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await player.GetAsync("/api/admin/users")).StatusCode);

        (await admin.PostAsync($"/api/admin/users/{me.Id}/unlock", null)).EnsureSuccessStatusCode();

        // The player's existing session picks up the change without signing in again.
        Assert.Equal("active", (await player.MeOrNull())!.Status);
    }

    [Fact]
    public async Task Promotion_takes_effect_in_the_existing_session()
    {
        var (admin, _) = await _app.Admin();
        var player = _app.Browser();
        var me = await player.RegisterOk("mira");
        await admin.PostAsync($"/api/admin/users/{me.Id}/unlock", null);

        (await admin.PostAsJsonAsync($"/api/admin/users/{me.Id}/admin", new { isAdmin = true })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.OK, (await player.GetAsync("/api/admin/users")).StatusCode);
    }

    [Fact]
    public async Task Usernames_are_unique_ignoring_case_including_umlauts()
    {
        await _app.Admin();
        await _app.Browser().RegisterOk("Jörg");

        var response = await _app.Browser().Register("JÖRG");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("username_taken", await response.ErrorCode());
    }

    [Theory]
    [InlineData("ab", Api.Password, "invalid_username")]
    [InlineData("has space", Api.Password, "invalid_username")]
    [InlineData("valid_name", "short", "invalid_password")]
    public async Task Registration_validates_input(string username, string password, string expected)
    {
        var response = await _app.Browser().Register(username, password);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expected, await response.ErrorCode());
    }

    [Theory]
    [InlineData("J\u043Erg")]      // Cyrillic "о" inside a Latin name: a look-alike of "Jorg"
    [InlineData("p\u0430ypal")]    // Cyrillic "а"
    public async Task Usernames_mixing_latin_and_cyrillic_are_rejected(string username)
    {
        var response = await _app.Browser().Register(username);

        Assert.Equal("invalid_username", await response.ErrorCode());
    }

    [Theory]
    [InlineData("Jörg_Straße")]
    [InlineData("Иван")]
    public async Task Usernames_in_a_single_script_are_fine(string username)
    {
        await _app.Browser().RegisterOk(username);
    }

    [Fact]
    public async Task The_last_active_admin_cannot_be_demoted_locked_or_deleted()
    {
        // Through the API an admin can never remove the last admin (that would be themselves), but two admins
        // acting at the same moment could. The store enforces the rule inside each statement.
        var (_, me) = await _app.Admin();
        var users = _app.Services.GetRequiredService<GhostQuillDM.Accounts.UserStore>();

        Assert.Equal(GhostQuillDM.Accounts.UserStore.ChangeResult.LastAdmin, await users.SetAdminAsync(me.Id, false));
        Assert.Equal(GhostQuillDM.Accounts.UserStore.ChangeResult.LastAdmin, await users.LockAsync(me.Id));
        Assert.Equal(GhostQuillDM.Accounts.UserStore.ChangeResult.LastAdmin, await users.DeleteAsync(me.Id));
        Assert.Equal(GhostQuillDM.Accounts.UserStore.ChangeResult.NotFound, await users.LockAsync(9999));
        Assert.True((await users.FindByIdAsync(me.Id))!.IsAdmin);
    }

    [Fact]
    public async Task Another_admin_can_be_demoted_while_one_remains()
    {
        var (admin, _) = await _app.Admin();
        var second = _app.Browser();
        var me = await second.RegisterOk("mira");
        await admin.PostAsync($"/api/admin/users/{me.Id}/unlock", null);
        await admin.PostAsJsonAsync($"/api/admin/users/{me.Id}/admin", new { isAdmin = true });

        var demote = await admin.PostAsJsonAsync($"/api/admin/users/{me.Id}/admin", new { isAdmin = false });

        Assert.Equal(HttpStatusCode.NoContent, demote.StatusCode);
    }

    [Fact]
    public async Task Closed_registration_rejects_new_users()
    {
        var (admin, _) = await _app.Admin();
        (await admin.PutAsJsonAsync("/api/admin/settings", new { registrationOpen = false })).EnsureSuccessStatusCode();

        var response = await _app.Browser().Register("latecomer");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("registration_closed", await response.ErrorCode());
    }

    [Fact]
    public async Task Wrong_password_is_rejected_without_revealing_whether_the_user_exists()
    {
        await _app.Admin();

        var wrongPassword = await _app.Browser().Login("admin", "not the password");
        var unknownUser = await _app.Browser().Login("nobody", "not the password");

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal("invalid_credentials", await wrongPassword.ErrorCode());
        Assert.Equal("invalid_credentials", await unknownUser.ErrorCode());
    }

    [Fact]
    public async Task Locking_a_user_ends_their_session_and_blocks_sign_in()
    {
        var (admin, _) = await _app.Admin();
        var player = _app.Browser();
        var me = await player.RegisterOk("mira");
        await admin.PostAsync($"/api/admin/users/{me.Id}/unlock", null);

        (await admin.PostAsync($"/api/admin/users/{me.Id}/lock", null)).EnsureSuccessStatusCode();

        Assert.Null(await player.MeOrNull());
        var login = await _app.Browser().Login("mira");
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("account_locked", await login.ErrorCode());
    }

    [Fact]
    public async Task Changing_the_password_ends_other_sessions_but_keeps_this_one()
    {
        var (here, _) = await _app.Admin();
        var elsewhere = _app.Browser();
        (await elsewhere.Login("admin")).EnsureSuccessStatusCode();

        var change = await here.PostAsJsonAsync("/api/auth/password", new { currentPassword = Api.Password, newPassword = "a brand new secret" });

        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
        Assert.NotNull(await here.MeOrNull());
        Assert.Null(await elsewhere.MeOrNull());
        (await _app.Browser().Login("admin", "a brand new secret")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Changing_the_password_requires_the_current_one()
    {
        var (admin, _) = await _app.Admin();

        var response = await admin.PostAsJsonAsync("/api/auth/password", new { currentPassword = "guess", newPassword = "a brand new secret" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("wrong_password", await response.ErrorCode());
    }

    [Fact]
    public async Task Admin_reset_gives_a_temporary_password_that_must_be_changed()
    {
        var (admin, _) = await _app.Admin();
        var player = _app.Browser();
        var me = await player.RegisterOk("mira");
        await admin.PostAsync($"/api/admin/users/{me.Id}/unlock", null);
        await admin.PostAsJsonAsync($"/api/admin/users/{me.Id}/admin", new { isAdmin = true });

        var reset = await admin.PostAsync($"/api/admin/users/{me.Id}/reset-password", null);
        var temporary = (await reset.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TempPassword>())!.TemporaryPassword;

        Assert.Null(await player.MeOrNull());
        (await player.Login("mira", temporary)).EnsureSuccessStatusCode();
        Assert.True((await player.MeOrNull())!.MustChangePassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await player.GetAsync("/api/admin/users")).StatusCode);

        await player.PostAsJsonAsync("/api/auth/password", new { currentPassword = temporary, newPassword = "my own new password" });

        Assert.False((await player.MeOrNull())!.MustChangePassword);
        Assert.Equal(HttpStatusCode.OK, (await player.GetAsync("/api/admin/users")).StatusCode);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("admin")]
    [InlineData("reset-password")]
    public async Task Admins_cannot_lock_demote_or_reset_themselves(string action)
    {
        var (admin, me) = await _app.Admin();

        var response = await admin.PostAsJsonAsync($"/api/admin/users/{me.Id}/{action}", new { isAdmin = false });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("cannot_change_self", await response.ErrorCode());
    }

    [Fact]
    public async Task Deleted_users_lose_their_session()
    {
        var (admin, _) = await _app.Admin();
        var player = _app.Browser();
        var me = await player.RegisterOk("mira");

        (await admin.DeleteAsync($"/api/admin/users/{me.Id}")).EnsureSuccessStatusCode();

        Assert.Null(await player.MeOrNull());
        var users = await admin.GetFromJsonAsync<List<UserRow>>("/api/admin/users");
        Assert.DoesNotContain(users!, u => u.Username == "mira");
    }

    [Fact]
    public async Task Interface_language_is_saved_per_user()
    {
        var (admin, _) = await _app.Admin();

        (await admin.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        var invalid = await admin.PutAsJsonAsync("/api/auth/me/language", new { language = "fr" });

        Assert.Equal("en", (await admin.MeOrNull())!.UiLanguage);
        Assert.Equal("invalid_language", await invalid.ErrorCode());
    }

    [Fact]
    public async Task Sessions_survive_a_server_restart()
    {
        var raw = _app.CreateClient(new() { HandleCookies = false });
        var register = await raw.Register("admin");
        var cookie = register.Headers.GetValues("Set-Cookie").First().Split(';')[0];

        // A new server instance on the same data directory must read the persisted Data Protection keys.
        using var restarted = new TestApp(dataDirectory: _app.DataDirectory);
        var client = restarted.CreateClient(new() { HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", cookie);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
    }
}

public sealed class RateLimitTests
{
    [Fact]
    public async Task Sign_in_attempts_are_rate_limited()
    {
        using var app = new TestApp(authRequestsPerMinute: 3);
        var client = app.Browser();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            statuses.Add((await client.Login("nobody", "whatever-password")).StatusCode);
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], statuses);
    }
}
