using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MMUCS.Core;

/// <summary>
/// The encryption of a repository's tester files (its tester list and tester zips, <see cref="ModRepository"/>), opened
/// with the tester key typed in the Mods view's Settings. Made from HMAC-SHA256 alone, so the repository's deploy.py
/// makes the same files with nothing but Python's standard library:
/// <code>
/// "MMUCSTK1" | salt (16) | nonce (16) | ciphertext | tag (32)
/// enc key ‖ mac key = PBKDF2-HMAC-SHA256(key as UTF-8, salt, 200000 rounds, 64 bytes)
/// ciphertext = plain XOR (HMAC(enc key, nonce ‖ block number as 8 bytes big-endian) for blocks 0, 1, …)
/// tag = HMAC(mac key, everything before the tag)
/// </code>
/// The tag is checked before anything is decrypted, so a wrong key or a damaged file is refused whole.
/// </summary>
public static class TesterCrypto
{
    private static readonly byte[] Magic = "MMUCSTK1"u8.ToArray();
    private const int SaltSize = 16, NonceSize = 16, TagSize = 32, Rounds = 200_000;
    private const int Header = 8 + SaltSize + NonceSize;

    /// <summary>Encrypts <paramref name="plain"/> with <paramref name="key"/>, with a fresh salt and nonce each time.</summary>
    public static byte[] Encrypt(byte[] plain, string key)
    {
        var file = new byte[Header + plain.Length + TagSize];
        Magic.CopyTo(file, 0);
        RandomNumberGenerator.Fill(file.AsSpan(8, SaltSize + NonceSize));
        var (enc, mac) = Keys(key, file.AsSpan(8, SaltSize));
        plain.CopyTo(file, Header);
        Xor(enc, file.AsSpan(8 + SaltSize, NonceSize), file.AsSpan(Header, plain.Length));
        HMACSHA256.HashData(mac, file.AsSpan(0, Header + plain.Length), file.AsSpan(Header + plain.Length));
        return file;
    }

    /// <summary>Decrypts a file <see cref="Encrypt"/> made; a wrong key or a damaged file throws <see cref="InvalidDataException"/>.</summary>
    public static byte[] Decrypt(byte[] file, string key)
    {
        if (file.Length < Header + TagSize || !file.AsSpan(0, 8).SequenceEqual(Magic))
            throw new InvalidDataException("not a tester file");
        int length = file.Length - Header - TagSize;
        var (enc, mac) = Keys(key, file.AsSpan(8, SaltSize));
        Span<byte> tag = stackalloc byte[TagSize];
        HMACSHA256.HashData(mac, file.AsSpan(0, Header + length), tag);
        if (!CryptographicOperations.FixedTimeEquals(tag, file.AsSpan(Header + length)))
            throw new InvalidDataException("the tester key doesn't open it");
        var plain = file.AsSpan(Header, length).ToArray();
        Xor(enc, file.AsSpan(8 + SaltSize, NonceSize), plain);
        return plain;
    }

    private static (byte[] Enc, byte[] Mac) Keys(string key, ReadOnlySpan<byte> salt)
    {
        var both = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(key ?? ""), salt, Rounds, HashAlgorithmName.SHA256, 64);
        return (both[..32], both[32..]);
    }

    private static void Xor(byte[] enc, ReadOnlySpan<byte> nonce, Span<byte> data)
    {
        Span<byte> counter = stackalloc byte[NonceSize + 8];
        nonce.CopyTo(counter);
        Span<byte> block = stackalloc byte[32];
        for (long i = 0, at = 0; at < data.Length; i++, at += 32)
        {
            BinaryPrimitives.WriteInt64BigEndian(counter[NonceSize..], i);
            HMACSHA256.HashData(enc, counter, block);
            var part = data.Slice((int)at, (int)Math.Min(32, data.Length - at));
            for (int j = 0; j < part.Length; j++) part[j] ^= block[j];
        }
    }
}
