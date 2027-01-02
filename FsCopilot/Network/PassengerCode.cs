namespace FsCopilot.Network;

using System.Security.Cryptography;

/// <summary>
/// The code passengers join with: 2 random characters, then the pilot's own code shifted by a keystream made from
/// them. Nothing to look up on the server, so it works with any relay. Not encryption: it keeps the pilot code off
/// the passengers' screens, no more.
/// </summary>
public static class PassengerCode
{
    public const int Length = 10;
    private const int Salt = 2;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    public static string Make(string peerId) => Make(peerId, Random.String(Salt));

    internal static string Make(string peerId, string salt) => salt + Shift(peerId, salt, 1);

    /// <returns>The pilot's code, or null when this isn't a passenger code.</returns>
    public static string? Target(string? code) =>
        code is { Length: Length } && code.All(Alphabet.Contains) ? Shift(code[Salt..], code[..Salt], -1) : null;

    private static string Shift(string text, string salt, int way)
    {
        var key = SHA256.HashData(Encoding.ASCII.GetBytes("FS Copilot passenger " + salt));
        return string.Concat(text.Select((c, i) =>
            Alphabet[(Alphabet.IndexOf(c) + way * (key[i] % Alphabet.Length) + Alphabet.Length) % Alphabet.Length]));
    }
}
