using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ReadyKvm.Core.Security;

namespace ReadyKvm.Core.Tests;

public class SecurityTests
{
    private sealed class Policy(string key, bool trusted, params Guid[] blocked) : IHandshakePolicy
    {
        /// <summary>Further keys accepted on top of <c>key</c> (like a key a PC was paired with).</summary>
        public string[] AlsoAccepted { get; init; } = [];

        public IReadOnlyList<HandshakeSecret> GetSecrets(AuthMode mode, Guid peerId) => mode switch
        {
            AuthMode.SecurityKey => AlsoAccepted.Append(key).Select(HandshakeSecret.FromKey).ToList(),
            AuthMode.TrustedNetwork when trusted => [HandshakeSecret.TrustedNetwork],
            _ => [],
        };

        public bool IsBlocked(Guid peerId) => blocked.Contains(peerId);
    }

    private static readonly LocalIdentity Client = LocalIdentity.CreateNew(Guid.NewGuid(), "CLIENT");
    private static readonly LocalIdentity Server = LocalIdentity.CreateNew(Guid.NewGuid(), "SERVER");

    [Fact]
    public async Task Each_side_learns_the_others_identity_and_both_show_the_same_code()
    {
        var key = SecurityKey.Generate();
        var (client, server) = await HandshakeAsync(AuthMode.SecurityKey, new Policy(key, false), new Policy(key, false));
        using (client)
        using (server)
        {
            Assert.Equal(Server.PublicKey, client.RemoteIdentityKey);
            Assert.Equal(Client.PublicKey, server.RemoteIdentityKey);
            Assert.Matches(@"^\d{3} \d{3}$", client.VerificationCode);
            Assert.Equal(client.VerificationCode, server.VerificationCode);
        }
    }

    [Fact]
    public void Verification_code_is_symmetric_and_differs_for_another_pc()
    {
        var other = LocalIdentity.CreateNew(Guid.NewGuid(), "OTHER");
        Assert.Equal(
            LocalIdentity.VerificationCode(Client.PublicKey, Server.PublicKey),
            LocalIdentity.VerificationCode(Server.PublicKey, Client.PublicKey));
        Assert.NotEqual(
            LocalIdentity.VerificationCode(Client.PublicKey, Server.PublicKey),
            LocalIdentity.VerificationCode(other.PublicKey, Server.PublicKey));
    }

    [Theory]
    [InlineData(AuthMode.SecurityKey)]
    [InlineData(AuthMode.TrustedNetwork)]
    public async Task Pc_presenting_someone_elses_identity_is_rejected(AuthMode mode)
    {
        // Copies the client's id and public identity key, but cannot sign with the client's private key.
        var impostor = new LocalIdentity(Client.MachineId, "CLIENT", LocalIdentity.GenerateKey(), advertisedPublicKey: Client.PublicKey);
        var key = SecurityKey.Generate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            return await SecureChannel.AcceptAsync(accepted.GetStream(), Server, new Policy(key, true), default);
        });

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var clientTask = SecureChannel.ConnectAsync(tcp.GetStream(), impostor, mode, new Policy(key, true), default);

        var serverError = await Assert.ThrowsAsync<HandshakeException>(() => serverTask);
        Assert.Equal(HandshakeFailure.IdentityInvalid, serverError.Reason);
        await Assert.ThrowsAsync<HandshakeException>(() => clientTask);
    }

    [Fact]
    public void Generated_keys_are_valid_and_formatted()
    {
        var key = SecurityKey.Generate();
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$", key);
        Assert.True(SecurityKey.IsValid(key));
        Assert.NotEqual(key, SecurityKey.Generate());
    }

    [Fact]
    public void Key_formatting_does_not_change_the_secret()
    {
        Assert.Equal(SecurityKey.DerivePsk("ABCD-EFGH-JKLM-NPQR"), SecurityKey.DerivePsk("abcd efgh jklm npqr"));
        Assert.NotEqual(SecurityKey.DerivePsk("ABCD-EFGH-JKLM-NPQR"), SecurityKey.DerivePsk("ABCD-EFGH-JKLM-NPQS"));
        Assert.False(SecurityKey.IsValid("short"));
    }

    [Theory]
    [InlineData("", "____-____-____-____")]
    [InlineData("K7QM", "-____-____-____")]
    [InlineData("K7QM-3", "___-____-____")]
    [InlineData("K7QM-3XRW-PZ9D-HT4", "_")]
    [InlineData("K7QM-3XRW-PZ9D-HT4C", "")]
    [InlineData("K7QM-3XRW-PZ9D-HT4C-AB", "")]
    public void A_key_box_shows_the_blanks_still_to_fill(string typed, string blanks)
    {
        Assert.Equal(blanks, SecurityKey.BlanksAfter(typed));
        if (typed.Length <= SecurityKey.Blanks.Length)
        {
            // What's typed and the blanks make a whole key, with every dash in its place.
            var whole = typed + blanks;
            Assert.Equal(SecurityKey.Blanks.Length, whole.Length);
            Assert.Equal([4, 9, 14], Enumerable.Range(0, whole.Length).Where(i => whole[i] == '-'));
        }
    }

    [Fact]
    public void A_key_being_typed_gets_its_dashes_and_capitals_put_in()
    {
        // Typed one letter at a time, the caret at the end: a dash appears once a fifth letter follows four.
        Assert.Equal(("K7QM", 4), SecurityKey.FormatWhileTyping("k7qm", 4));
        Assert.Equal(("K7QM-3", 6), SecurityKey.FormatWhileTyping("K7QM3", 5));
        Assert.Equal(("K7QM-3XRW-PZ9D-HT4C", 19), SecurityKey.FormatWhileTyping("K7QM-3XRW-PZ9D-HT4c", 19));

        // Pasted with spaces, other dashes or none at all.
        Assert.Equal(("K7QM-3XRW-PZ9D-HT4C", 19), SecurityKey.FormatWhileTyping("k7qm 3xrw pz9d ht4c", 19));
        Assert.Equal(("K7QM-3XRW-PZ9D-HT4C", 19), SecurityKey.FormatWhileTyping("K7QM3XRWPZ9DHT4C", 16));

        // A typed dash changes nothing, and deleting the letter after a dash takes the dash away too.
        Assert.Equal(("K7QM", 4), SecurityKey.FormatWhileTyping("K7QM-", 5));
        Assert.Equal(("K7QM-3X", 7), SecurityKey.FormatWhileTyping("K7QM-3X-", 8));

        // Edited in the middle: the caret stays right after the letter it followed.
        Assert.Equal(("K7QA-M3XR-W", 4), SecurityKey.FormatWhileTyping("K7QAM-3XRW", 4)); // "A" typed after "Q"
        Assert.Equal(("K7QM-XRW", 4), SecurityKey.FormatWhileTyping("K7QM-XRW", 5)); // "3" deleted after the dash
        Assert.Equal(("", 0), SecurityKey.FormatWhileTyping(null, 3));
    }

    [Fact]
    public async Task Same_key_connects_and_exchanges_encrypted_data()
    {
        var key = SecurityKey.Generate();
        var (client, server) = await HandshakeAsync(AuthMode.SecurityKey, new Policy(key, false), new Policy(key, false));
        using (client)
        using (server)
        {
            Assert.Equal(Server.MachineId, client.RemoteId);
            Assert.Equal(Client.MachineId, server.RemoteId);
            Assert.Equal("SERVER", client.RemoteName);
            Assert.True(client.IsInitiator);
            Assert.False(server.IsInitiator);

            var payload = RandomNumberGenerator.GetBytes(100_000);
            await client.SendAsync(payload, default);
            Assert.Equal(payload, await server.ReceiveAsync(default));

            await server.SendAsync("pong"u8.ToArray(), default);
            Assert.Equal("pong"u8.ToArray(), await client.ReceiveAsync(default));
        }
    }

    [Fact]
    public async Task Different_keys_fail_on_both_sides()
    {
        var ex = await Assert.ThrowsAsync<HandshakeException>(() =>
            HandshakeAsync(AuthMode.SecurityKey, new Policy(SecurityKey.Generate(), false), new Policy(SecurityKey.Generate(), false)));
        Assert.Equal(HandshakeFailure.AuthenticationFailed, ex.Reason);
    }

    [Fact]
    public async Task Server_accepts_any_key_it_knows_for_the_pc_and_both_sides_know_which()
    {
        // The server's own key differs, but it was paired with the client's key: either key works.
        var clientKey = SecurityKey.Generate();
        var serverPolicy = new Policy(SecurityKey.Generate(), false) { AlsoAccepted = [clientKey] };
        var (client, server) = await HandshakeAsync(AuthMode.SecurityKey, new Policy(clientKey, false), serverPolicy);
        using (client)
        using (server)
        {
            Assert.Equal(clientKey, client.UsedKey);
            Assert.Equal(clientKey, server.UsedKey);

            var payload = RandomNumberGenerator.GetBytes(1000);
            await client.SendAsync(payload, default);
            Assert.Equal(payload, await server.ReceiveAsync(default));
            await server.SendAsync(payload, default);
            Assert.Equal(payload, await client.ReceiveAsync(default));
        }

        // A key the server doesn't know for this PC still fails.
        var ex = await Assert.ThrowsAsync<HandshakeException>(() =>
            HandshakeAsync(AuthMode.SecurityKey, new Policy(SecurityKey.Generate(), false), serverPolicy));
        Assert.Equal(HandshakeFailure.AuthenticationFailed, ex.Reason);
    }

    [Fact]
    public async Task Trusted_mode_needs_no_shared_key()
    {
        var (client, server) = await HandshakeAsync(
            AuthMode.TrustedNetwork, new Policy(SecurityKey.Generate(), true), new Policy(SecurityKey.Generate(), true));
        Assert.Equal(AuthMode.TrustedNetwork, client.Mode);
        Assert.Equal(AuthMode.TrustedNetwork, server.Mode);
        client.Dispose();
        server.Dispose();
    }

    [Fact]
    public async Task Trusted_mode_rejected_when_server_is_not_on_a_trusted_network()
    {
        var ex = await Assert.ThrowsAsync<HandshakeException>(() =>
            HandshakeAsync(AuthMode.TrustedNetwork, new Policy("x", true), new Policy("y", false)));
        Assert.Equal(HandshakeFailure.TrustedNetworkUnavailable, ex.Reason);
    }

    [Fact]
    public async Task Blocked_client_is_rejected()
    {
        var key = SecurityKey.Generate();
        var ex = await Assert.ThrowsAsync<HandshakeException>(() =>
            HandshakeAsync(AuthMode.SecurityKey, new Policy(key, false), new Policy(key, false, Client.MachineId)));
        Assert.Equal(HandshakeFailure.Blocked, ex.Reason);
    }

    [Fact]
    public async Task Tampered_frame_is_detected()
    {
        var key = SecurityKey.Generate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        TcpClient? accepted = null;
        var serverTask = Task.Run(async () =>
        {
            accepted = await listener.AcceptTcpClientAsync();
            return await SecureChannel.AcceptAsync(accepted.GetStream(), Server, new Policy(key, false), default);
        });

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var client = await SecureChannel.ConnectAsync(tcp.GetStream(), Client, AuthMode.SecurityKey, new Policy(key, false), default);
        using var server = await serverTask;

        // Write a forged frame (10 bytes + 16-byte tag of zeros) straight to the socket.
        var forged = new byte[4 + 10 + 16];
        BitConverter.TryWriteBytes(forged.AsSpan(0, 4), 26);
        await tcp.GetStream().WriteAsync(forged);
        await Assert.ThrowsAnyAsync<CryptographicException>(async () => await server.ReceiveAsync(default));
        accepted?.Dispose();
    }

    private static async Task<(SecureChannel Client, SecureChannel Server)> HandshakeAsync(
        AuthMode mode, IHandshakePolicy clientPolicy, IHandshakePolicy serverPolicy)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            var accepted = await listener.AcceptTcpClientAsync();
            try
            {
                return await SecureChannel.AcceptAsync(accepted.GetStream(), Server, serverPolicy, default);
            }
            catch
            {
                accepted.Dispose(); // like PeerManager: a failed handshake drops the connection
                throw;
            }
        });

        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<SecureChannel> clientTask = SecureChannel.ConnectAsync(tcp.GetStream(), Client, mode, clientPolicy, timeout.Token);

        // Report the client's view of a failure, but make sure the server side failed too.
        try
        {
            var client = await clientTask;
            var server = await serverTask;
            return (client, server);
        }
        catch (HandshakeException)
        {
            tcp.Dispose();
            await Assert.ThrowsAnyAsync<Exception>(() => serverTask);
            throw;
        }
    }
}
