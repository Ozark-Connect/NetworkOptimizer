using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Web.Services.Ssh;
using Renci.SshNet.Common;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Ssh;

public class SshRootRetryTests
{
    private readonly SshRootRetry _retry = new(NullLogger.Instance);
    private readonly List<string> _logins = [];
    private readonly Dictionary<string, Exception> _fails = [];

    private static SshConnectionException Dropped() => new("An established connection was aborted by the server.");

    private static SshConnectionInfo Device(string? key = "site/192.0.2.20", string? keyPath = "/keys/id", string username = "admin") =>
        new() { Host = "127.0.0.1", Username = username, Password = "pw", PrivateKeyPath = keyPath, RootRetryKey = key };

    private Task Connect(SshConnectionInfo connection) => _retry.ConnectAsync(connection, username =>
    {
        _logins.Add(username);
        return _fails.TryGetValue(username, out var ex) ? Task.FromException(ex) : Task.CompletedTask;
    });

    [Fact]
    public async Task ADroppedLogin_retries_as_root_and_remembers_only_that_device()
    {
        _fails["admin"] = Dropped();

        await Connect(Device());
        await Connect(Device());
        _logins.Should().Equal("admin", "root", "root");

        _logins.Clear();
        await Connect(Device("site/192.0.2.21"));
        _logins.Should().Equal("admin", "root");
    }

    [Fact]
    public async Task ALoginThatWorks_never_tries_root()
    {
        await Connect(Device());
        _logins.Should().Equal("admin");
    }

    [Fact]
    public async Task WhenRootFailsToo_the_configured_login_error_is_reported_and_nothing_is_remembered()
    {
        var first = Dropped();
        _fails["admin"] = first;
        _fails["root"] = new SshAuthenticationException("Permission denied (publickey).");

        (await FluentActions.Awaiting(() => Connect(Device())).Should().ThrowAsync<SshConnectionException>()).Which.Should().BeSameAs(first);
        await FluentActions.Awaiting(() => Connect(Device())).Should().ThrowAsync<SshConnectionException>();
        _logins.Should().Equal("admin", "root", "admin", "root");
    }

    [Fact]
    public async Task RootRefusedLater_goes_back_to_the_configured_username()
    {
        _fails["admin"] = Dropped();
        await Connect(Device());
        _fails.Clear();
        _fails["root"] = new SshAuthenticationException("Permission denied (publickey).");
        _logins.Clear();

        await Connect(Device());
        await Connect(Device());

        _logins.Should().Equal("root", "admin", "admin");
    }

    [Fact]
    public async Task ARefusedLogin_or_a_timeout_never_tries_root()
    {
        foreach (var ex in new Exception[] { new SshAuthenticationException("Permission denied (password)."), new SshOperationTimeoutException("timed out") })
        {
            _fails["admin"] = ex;
            await FluentActions.Awaiting(() => Connect(Device())).Should().ThrowAsync<Exception>();
        }
        _logins.Should().Equal("admin", "admin");
    }

    [Theory]
    [InlineData(null, "/keys/id", "admin")]
    [InlineData("site/192.0.2.20", null, "admin")]
    [InlineData("site/192.0.2.20", "/keys/id", "root")]
    public async Task OtherHosts_password_only_logins_and_root_itself_are_left_alone(string? key, string? keyPath, string username)
    {
        _fails[username] = Dropped();
        await FluentActions.Awaiting(() => Connect(Device(key, keyPath, username))).Should().ThrowAsync<SshConnectionException>();
        _logins.Should().Equal(username);
    }
}
