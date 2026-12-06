using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Users;
using FinTeczka.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FinTeczka.Web.Tests;

/// <summary>
/// Passkeys na wbudowanej obsłudze z .NET 10 (PasskeyHandler) przez adapter magazynu aplikacji: programowy uwierzytelniacz (klucz P-256,
/// odpowiedzi CBOR jak w przeglądarce) dodaje passkey i loguje się nim - bez prawdziwego urządzenia.
/// </summary>
public sealed class PasskeyCeremoniesTests
{
    private const string Host = "finteczka.example";
    private const string Origin = "https://" + Host;

    private static (PasskeyCeremonies Ceremonies, InMemoryPasskeys Passkeys, User User, InMemoryUsers Users) Create()
    {
        var user = new User { UserName = "jan", DisplayName = "Jan" };
        var users = new InMemoryUsers(user);
        var passkeys = new InMemoryPasskeys();
        var manager = new UserManager<User>(new PasskeyUserStore(users, passkeys), Options.Create(new IdentityOptions()), new PasswordHasher<User>(), [], [],
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), new ServiceCollection().BuildServiceProvider(), NullLogger<UserManager<User>>.Instance);
        var options = new IdentityPasskeyOptions();
        PasskeyCeremonies.Configure(options); // te same opcje co w aplikacji (Program.cs)
        var handler = new PasskeyHandler<User>(manager, Options.Create(options));
        return (new PasskeyCeremonies(handler, passkeys, new EphemeralDataProtectionProvider(), TimeProvider.System), passkeys, user, users);
    }

    private static DefaultHttpContext Http()
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(Host);
        return http;
    }

    [Fact]
    public async Task Passkey_is_added_with_a_prf_request_and_then_signs_in_without_a_password_updating_its_counter()
    {
        var (ceremonies, passkeys, user, _) = Create();
        var device = new SoftwareAuthenticator();

        var creation = await ceremonies.CreationOptionsAsync(user, Http());
        var options = JsonNode.Parse(creation.Options)!;
        Assert.NotNull(options["extensions"]?["prf"]); // prośba o PRF - passkey może potem otwierać dane
        Assert.Equal(Host, options["rp"]?["id"]?.GetValue<string>() ?? Host);
        var userHandle = options["user"]!["id"]!.GetValue<string>();

        var stored = await ceremonies.RegisterAsync(user, device.Create(options), creation.State, "  Telefon  ", prfCapable: true, Http());

        Assert.NotNull(stored);
        Assert.Equal(("Telefon", true, user.Id), (stored.Name, stored.PrfCapable, stored.UserId));
        Assert.Equal(device.CredentialId, stored.CredentialId);

        // Logowanie bez hasła: opcje bez użytkownika (passkey z urządzenia) z wejściem PRF, potem podpis urządzenia.
        var request = await ceremonies.RequestOptionsAsync(null, Http(), PasskeyPurpose.SignIn);
        var requestOptions = JsonNode.Parse(request.Options)!;
        Assert.Equal(PasskeyCeremonies.PrfSalt, requestOptions["extensions"]!["prf"]!["eval"]!["first"]!.GetValue<string>());

        var signedIn = await ceremonies.AssertAsync(device.Get(requestOptions, userHandle), request.State, Http(), PasskeyPurpose.SignIn);

        Assert.NotNull(signedIn);
        Assert.Equal((user.Id, stored.Id), (signedIn.Value.User.Id, signedIn.Value.Passkey.Id));
        Assert.Equal(1, passkeys.Items.Single().SignCount);
        Assert.NotNull(passkeys.Items.Single().LastUsedAtUtc);
    }

    [Fact]
    public async Task Forged_signature_foreign_origin_and_tampered_state_are_rejected()
    {
        var (ceremonies, _, user, users) = Create();
        var device = new SoftwareAuthenticator();
        var creation = await ceremonies.CreationOptionsAsync(user, Http());
        var userHandle = JsonNode.Parse(creation.Options)!["user"]!["id"]!.GetValue<string>();
        Assert.Null(await ceremonies.RegisterAsync(user, device.Create(JsonNode.Parse(creation.Options)!), creation.State + "x", null, false, Http())); // podrobiony stan
        creation = await ceremonies.CreationOptionsAsync(user, Http());
        Assert.NotNull(await ceremonies.RegisterAsync(user, device.Create(JsonNode.Parse(creation.Options)!), creation.State, null, false, Http()));

        var request = await ceremonies.RequestOptionsAsync(null, Http(), PasskeyPurpose.SignIn);
        Assert.Null(await ceremonies.AssertAsync(device.Get(JsonNode.Parse(request.Options)!, userHandle, forgeSignature: true), request.State, Http(), PasskeyPurpose.SignIn));

        request = await ceremonies.RequestOptionsAsync(null, Http(), PasskeyPurpose.SignIn);
        Assert.Null(await ceremonies.AssertAsync(device.Get(JsonNode.Parse(request.Options)!, userHandle, origin: "https://phishing.example"), request.State, Http(), PasskeyPurpose.SignIn));

        // Stan logowania bez hasła nie przechodzi w ścieżce włączania otwierania danych (ta wymaga hasła przy opcjach).
        request = await ceremonies.RequestOptionsAsync(null, Http(), PasskeyPurpose.SignIn);
        Assert.Null(await ceremonies.AssertAsync(device.Get(JsonNode.Parse(request.Options)!, userHandle), request.State, Http(), PasskeyPurpose.OpenData));

        // Konto wyłączone przez administratora - passkey już nie loguje.
        user.IsActive = false;
        request = await ceremonies.RequestOptionsAsync(null, Http(), PasskeyPurpose.SignIn);
        Assert.Null(await ceremonies.AssertAsync(device.Get(JsonNode.Parse(request.Options)!, userHandle), request.State, Http(), PasskeyPurpose.SignIn));
        Assert.Single(users.All);
    }

    /// <summary>Uwierzytelniacz w pamięci: klucz P-256, poświadczenie „none” i podpisy ES256, jak urządzenie z passkeyem.</summary>
    private sealed class SoftwareAuthenticator
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _credentialId = RandomNumberGenerator.GetBytes(32);
        private uint _counter;

        public string CredentialId => Base64Url.EncodeToString(_credentialId);

        public string Create(JsonNode options, string origin = Origin)
        {
            var clientData = ClientData("webauthn.create", options["challenge"]!.GetValue<string>(), origin);
            var parameters = _key.ExportParameters(false);
            var cose = Cbor.Map((1, 2), (3, -7), (-1, 1), (-2, parameters.Q.X!), (-3, parameters.Q.Y!));
            byte[] authData = [.. RpIdHash(), 0x45, .. Counter(0), .. new byte[16], (byte)(_credentialId.Length >> 8), (byte)_credentialId.Length, .. _credentialId, .. cose];
            var attestation = Cbor.Map(("fmt", "none"), ("attStmt", new Cbor.Raw(Cbor.Map())), ("authData", authData));
            return JsonSerializer.Serialize(new
            {
                id = CredentialId, rawId = CredentialId, type = "public-key", authenticatorAttachment = "platform",
                clientExtensionResults = new { },
                response = new { clientDataJSON = Base64Url.EncodeToString(clientData), attestationObject = Base64Url.EncodeToString(attestation), transports = new[] { "internal" } },
            });
        }

        public string Get(JsonNode options, string userHandle, string origin = Origin, bool forgeSignature = false)
        {
            var clientData = ClientData("webauthn.get", options["challenge"]!.GetValue<string>(), origin);
            byte[] authData = [.. RpIdHash(), 0x05, .. Counter(++_counter)];
            var signature = _key.SignData([.. authData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            if (forgeSignature)
            {
                signature[^1] ^= 1;
            }

            return JsonSerializer.Serialize(new
            {
                id = CredentialId, rawId = CredentialId, type = "public-key", authenticatorAttachment = "platform",
                clientExtensionResults = new { },
                response = new
                {
                    clientDataJSON = Base64Url.EncodeToString(clientData), authenticatorData = Base64Url.EncodeToString(authData),
                    signature = Base64Url.EncodeToString(signature), userHandle,
                },
            });
        }

        private static byte[] ClientData(string type, string challenge, string origin) =>
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type, challenge, origin, crossOrigin = false }));

        private static byte[] RpIdHash() => SHA256.HashData(Encoding.UTF8.GetBytes(Host));

        private static byte[] Counter(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
    }

    /// <summary>Minimalny zapis CBOR (RFC 8949) - liczby, teksty, bajty i mapy, jak w odpowiedziach WebAuthn.</summary>
    private static class Cbor
    {
        public sealed record Raw(byte[] Bytes);

        public static byte[] Map(params (object Key, object Value)[] entries)
        {
            var output = new List<byte>();
            Head(output, 5, entries.Length);
            foreach (var (key, value) in entries)
            {
                Item(output, key);
                Item(output, value);
            }

            return [.. output];
        }

        private static void Item(List<byte> output, object value)
        {
            switch (value)
            {
                case int number when number >= 0:
                    Head(output, 0, number);
                    break;
                case int number:
                    Head(output, 1, -1 - number);
                    break;
                case byte[] bytes:
                    Head(output, 2, bytes.Length);
                    output.AddRange(bytes);
                    break;
                case string text:
                    var utf8 = Encoding.UTF8.GetBytes(text);
                    Head(output, 3, utf8.Length);
                    output.AddRange(utf8);
                    break;
                case Raw raw:
                    output.AddRange(raw.Bytes);
                    break;
                default:
                    throw new NotSupportedException(value.GetType().Name);
            }
        }

        private static void Head(List<byte> output, int major, int value)
        {
            if (value < 24)
            {
                output.Add((byte)(major << 5 | value));
            }
            else if (value < 256)
            {
                output.AddRange([(byte)(major << 5 | 24), (byte)value]);
            }
            else
            {
                output.AddRange([(byte)(major << 5 | 25), (byte)(value >> 8), (byte)value]);
            }
        }
    }

    private sealed class InMemoryUsers(User user) : IUserRepository
    {
        public List<User> All { get; } = [user];
        public Task<User?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult(All.FirstOrDefault(u => u.Id == id));
        public Task<User?> GetByUserNameAsync(string userName, CancellationToken ct = default) => Task.FromResult(All.FirstOrDefault(u => u.UserName == userName));
        public Task<IReadOnlyList<User>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<User>>(All);
        public Task<int> CountAsync(CancellationToken ct = default) => Task.FromResult(All.Count);
        public Task AddAsync(User user, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAsync(User user, CancellationToken ct = default) => Task.CompletedTask;

        public Task PatchAsync(Guid id, Action<User> change, CancellationToken ct = default)
        {
            change(All.Single(u => u.Id == id));
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryPasskeys : IPasskeyRepository
    {
        public List<UserPasskey> Items { get; } = [];
        public Task<IReadOnlyList<UserPasskey>> GetByUserAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UserPasskey>>(Items.Where(p => p.UserId == userId).ToList());
        public Task<UserPasskey?> FindByCredentialIdAsync(string credentialId, CancellationToken ct = default) =>
            Task.FromResult(Items.FirstOrDefault(p => p.CredentialId == credentialId));
        public Task<int> CountAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(Items.Count(p => p.UserId == userId));
        public Task<IReadOnlyCollection<Guid>> GetUserIdsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyCollection<Guid>>(Items.Select(p => p.UserId).Distinct().ToList());

        public Task AddAsync(UserPasskey passkey, CancellationToken ct = default)
        {
            Items.Add(passkey);
            return Task.CompletedTask;
        }

        public Task<UserPasskey?> UpdateAsync(Guid id, Action<UserPasskey> change, CancellationToken ct = default)
        {
            var passkey = Items.FirstOrDefault(p => p.Id == id);
            if (passkey is not null)
            {
                change(passkey);
            }

            return Task.FromResult(passkey);
        }

        public Task DeleteAsync(Guid userId, Guid id, CancellationToken ct = default) => Task.FromResult(Items.RemoveAll(p => p.UserId == userId && p.Id == id));
        public Task DeleteAllAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(Items.RemoveAll(p => p.UserId == userId));

        public Task ClearPrfWrapsAsync(Guid userId, CancellationToken ct = default)
        {
            Items.Where(p => p.UserId == userId).ToList().ForEach(p => p.PrfWrap = null);
            return Task.CompletedTask;
        }
    }
}
