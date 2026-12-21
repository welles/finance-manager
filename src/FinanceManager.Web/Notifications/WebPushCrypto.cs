using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Web.Notifications;

/// <summary>Message encryption for Web Push (RFC 8291, content coding aes128gcm of RFC 8188).</summary>
public static class WebPushCrypto
{
    /// <summary>Record size stated in the header; a push message is always a single record.</summary>
    private const int RecordSize = 4096;

    /// <summary>Largest plaintext that fits into one 4096-byte push message (header, padding delimiter, tag).</summary>
    public const int MaxPlaintext = RecordSize - 16 - 1 - 86;

    /// <summary>Encrypts <paramref name="plaintext"/> for the browser with the given public key and auth secret.</summary>
    public static byte[] Encrypt(byte[] plaintext, string p256dh, string auth)
    {
        using var server = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Encrypt(plaintext, Base64UrlEncoder.DecodeBytes(p256dh), Base64UrlEncoder.DecodeBytes(auth), server,
            RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>With a given server key and salt, for the test vector of RFC 8291.</summary>
    internal static byte[] Encrypt(byte[] plaintext, byte[] uaPublic, byte[] authSecret, ECDiffieHellman server, byte[] salt)
    {
        if (plaintext.Length > MaxPlaintext) throw new ArgumentException($"Push payload longer than {MaxPlaintext} bytes.", nameof(plaintext));
        if (uaPublic is not [0x04, ..] || uaPublic.Length != 65) throw new ArgumentException("Invalid browser key.", nameof(uaPublic));

        using var browser = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..] },
        });
        var asPublic = PublicKeyBytes(server.ExportParameters(false));
        var ecdhSecret = server.DeriveRawSecretAgreement(browser.PublicKey);

        // IKM = HKDF(auth_secret, ecdh_secret, "WebPush: info" || 0x00 || ua_public || as_public, 32)
        var keyInfo = Concat(Encoding.ASCII.GetBytes("WebPush: info\0"), uaPublic, asPublic);
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdhSecret, 32, authSecret, keyInfo);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

        // The only (and so last) record: plaintext followed by the delimiter 0x02, no further padding.
        var padded = new byte[plaintext.Length + 1];
        plaintext.CopyTo(padded, 0);
        padded[^1] = 0x02;
        var ciphertext = new byte[padded.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(cek, tag.Length)) aes.Encrypt(nonce, padded, ciphertext, tag);

        // Header: salt (16) || record size (4) || key id length (1) || key id = as_public (65)
        var header = new byte[16 + 4 + 1 + asPublic.Length];
        salt.CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16), RecordSize);
        header[20] = (byte)asPublic.Length;
        asPublic.CopyTo(header, 21);
        return Concat(header, ciphertext, tag);
    }

    /// <summary>Uncompressed point: 0x04 || X || Y.</summary>
    public static byte[] PublicKeyBytes(ECParameters key) => Concat([0x04], key.Q.X!, key.Q.Y!);

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }
        return result;
    }
}
