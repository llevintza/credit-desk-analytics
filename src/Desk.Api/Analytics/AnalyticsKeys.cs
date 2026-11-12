using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Desk.Api.Analytics;

/// <summary>
/// The pseudonymous keys of ADR-0034 §1 (#648): the first 64 bits of <c>HMAC-SHA256(ANALYTICS_KEY_SECRET, prefix + value)</c>,
/// one prefix per namespace, so an account, a tried identifier and a client address can never share a key by design.
/// Computed only on the server; without the secret a key reveals nothing.
/// <list type="bullet">
/// <item>Unset: the analytics identify and the sign-in telemetry are off (<see cref="Enabled"/> false), with one warning at start.</item>
/// <item>Set but under 32 bytes after base64 decoding, or not base64: start-up fails, naming the variable and nothing else.</item>
/// <item><c>ANALYTICS_KEY_SECRET_PREVIOUS</c> (optional, same rules) keeps old keys resolvable after a rotation (#649's admin mapping).</item>
/// </list>
/// </summary>
public sealed class AnalyticsKeys
{
    public const string SecretKey = "ANALYTICS_KEY_SECRET";
    public const string PreviousSecretKey = "ANALYTICS_KEY_SECRET_PREVIOUS";
    public const int MinSecretBytes = 32;

    internal const string UserPrefix = "desk.user.v1:";
    internal const string IdentifierPrefix = "desk.ident.v1:";
    internal const string AddressPrefix = "desk.addr.v1:";

    private readonly byte[]? _secret;
    private readonly byte[]? _previous;

    public AnalyticsKeys(IConfiguration config, ILogger<AnalyticsKeys> logger)
    {
        _secret = Decode(config[SecretKey], SecretKey);
        _previous = Decode(config[PreviousSecretKey], PreviousSecretKey);
        if (_secret is null)
            logger.LogWarning("{Key} is not set: the analytics key and the sign-in telemetry are off.", SecretKey);
    }

    /// <summary>The secret is set: keys can be computed.</summary>
    public bool Enabled => _secret is not null;

    /// <summary>A rotation's previous secret is set.</summary>
    public bool HasPrevious => _previous is not null;

    /// <summary>The account's key: <c>desk.user.v1:</c> + Identity's user id. Null when off.</summary>
    public long? User(Guid userId) => Key(_secret, UserPrefix, userId.ToString("D"));

    /// <summary>The account's key under the previous secret (#649's mapping after a rotation). Null when none is set.</summary>
    public long? PreviousUser(Guid userId) => Key(_previous, UserPrefix, userId.ToString("D"));

    /// <summary>
    /// The key of an identifier that matched no account: <c>desk.ident.v1:</c> + the identifier as Identity normalises it
    /// (<c>UserManager.NormalizeEmail</c> of the trimmed value; the caller passes it normalised). Never the raw value.
    /// </summary>
    public long? Identifier(string normalisedIdentifier) => Key(_secret, IdentifierPrefix, normalisedIdentifier);

    /// <summary>The client address's key: <c>desk.addr.v1:</c> + the <see cref="Limits.ClientAddress"/> key. The raw address is never stored.</summary>
    public long? Address(string clientAddressKey) => Key(_secret, AddressPrefix, clientAddressKey);

    /// <summary>As sent out (GA <c>user_id</c>, <c>GET /api/me</c>): 16 lowercase hex characters, the same 8 bytes.</summary>
    public static string Hex(long key) => ((ulong)key).ToString("x16", CultureInfo.InvariantCulture);

    /// <summary>The display label: <c>u-</c> plus the first 6 hex characters. For reading only; never an identity.</summary>
    public static string Label(long key) => "u-" + Hex(key)[..6];

    private static long? Key(byte[]? secret, string prefix, string value)
    {
        if (secret is null) return null;
        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(prefix + value), mac);
        return BinaryPrimitives.ReadInt64BigEndian(mac); // the first 8 bytes, as a signed bigint
    }

    private static byte[]? Decode(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value.Trim());
        }
        catch (FormatException)
        {
            // The message names the variable only, never its value.
            throw new InvalidOperationException($"{name} must be base64 of at least {MinSecretBytes} random bytes.");
        }
        if (bytes.Length < MinSecretBytes)
            throw new InvalidOperationException($"{name} must be base64 of at least {MinSecretBytes} random bytes.");
        return bytes;
    }
}
