using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ReInstallX.Core.Backup;

public sealed class WrongPasswordException() : Exception("The password is not correct.");

/// <summary>Public parameters needed to unlock an encrypted backup. Contains no secret.</summary>
public sealed class EncryptionInfo
{
    public string Algorithm { get; set; } = "AES-256-GCM";
    public string Kdf { get; set; } = "PBKDF2-HMAC-SHA512";
    public int Iterations { get; set; } = 600_000;
    public string Salt { get; set; } = "";
    /// <summary>The random data key, encrypted with the password-derived key (nonce + ciphertext + tag).</summary>
    public string WrappedKey { get; set; } = "";
}

/// <summary>
/// A random 256-bit data key protected by the user's password. Every file gets its own key derived from the data key
/// and a random salt, so nonces are never reused.
/// </summary>
public sealed class BackupKey
{
    private readonly byte[] _data;
    private BackupKey(byte[] data) => _data = data;

    public static (BackupKey Key, EncryptionInfo Info) Create(string password, int iterations = 600_000)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("A password is required.");
        var data = RandomNumberGenerator.GetBytes(32);
        var info = new EncryptionInfo { Iterations = iterations, Salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
        var nonce = RandomNumberGenerator.GetBytes(12);
        var (ct, tag) = (new byte[32], new byte[16]);
        using var gcm = new AesGcm(Derive(password, info), 16);
        gcm.Encrypt(nonce, data, ct, tag);
        info.WrappedKey = Convert.ToBase64String([.. nonce, .. ct, .. tag]);
        return (new(data), info);
    }

    public static BackupKey Unlock(string password, EncryptionInfo info)
    {
        var w = Convert.FromBase64String(info.WrappedKey);
        if (w.Length != 60 || info.Iterations is < 1000 or > 50_000_000) throw new InvalidDataException("The backup's encryption information is damaged.");
        var data = new byte[32];
        using var gcm = new AesGcm(Derive(password, info), 16);
        try { gcm.Decrypt(w.AsSpan(0, 12), w.AsSpan(12, 32), w.AsSpan(44, 16), data); }
        catch (AuthenticationTagMismatchException) { throw new WrongPasswordException(); }
        return new(data);
    }

    private static byte[] Derive(string password, EncryptionInfo info) =>
        Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(info.Salt), info.Iterations, HashAlgorithmName.SHA512, 32);

    internal AesGcm FileCipher(byte[] salt) => new(HKDF.DeriveKey(HashAlgorithmName.SHA256, _data, 32, salt, "ReInstallX file v1"u8.ToArray()), 16);
}

internal static class SealedFormat
{
    public static readonly byte[] Magic = "RIXSEAL1"u8.ToArray();
    public const int Chunk = 64 * 1024, Tag = 16, Header = 8 + 32;

    public static void Nonce(Span<byte> nonce, long index) { nonce.Clear(); BinaryPrimitives.WriteInt64LittleEndian(nonce, index); }
}

/// <summary>Writes an encrypted file in authenticated 64 KB chunks. The last chunk is marked, so truncation is detected.</summary>
public sealed class SealingStream : Stream
{
    private readonly Stream _out;
    private readonly AesGcm _gcm;
    private readonly byte[] _buf = new byte[SealedFormat.Chunk];
    private readonly byte[] _ct = new byte[SealedFormat.Chunk];
    private int _n;
    private long _index;
    private bool _done;

    public SealingStream(Stream output, BackupKey key)
    {
        _out = output;
        var salt = RandomNumberGenerator.GetBytes(32);
        _gcm = key.FileCipher(salt);
        _out.Write(SealedFormat.Magic);
        _out.Write(salt);
    }

    public override void Write(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            if (_n == _buf.Length) Emit(false);
            var take = Math.Min(data.Length, _buf.Length - _n);
            data[..take].CopyTo(_buf.AsSpan(_n));
            _n += take;
            data = data[take..];
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    private void Emit(bool final)
    {
        Span<byte> nonce = stackalloc byte[12], tag = stackalloc byte[16], aad = [final ? (byte)1 : (byte)0];
        SealedFormat.Nonce(nonce, _index++);
        _gcm.Encrypt(nonce, _buf.AsSpan(0, _n), _ct.AsSpan(0, _n), tag, aad);
        _out.Write(_ct, 0, _n);
        _out.Write(tag);
        _n = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_done) { _done = true; Emit(true); _gcm.Dispose(); CryptographicOperations.ZeroMemory(_buf); _out.Dispose(); }
        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => _out.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Seekable reader, so single files can be restored without decrypting a whole archive.</summary>
public sealed class UnsealingStream : Stream
{
    private readonly Stream _in;
    private readonly AesGcm _gcm;
    private readonly long _chunks;
    private readonly byte[] _plain = new byte[SealedFormat.Chunk];
    private readonly byte[] _ct = new byte[SealedFormat.Chunk + SealedFormat.Tag];
    private long _current = -1;

    public UnsealingStream(Stream input, BackupKey key)
    {
        _in = input;
        var h = new byte[SealedFormat.Header];
        if (_in.ReadAtLeast(h, h.Length, false) != h.Length || !h.AsSpan(0, 8).SequenceEqual(SealedFormat.Magic)) throw new InvalidDataException("Not an encrypted ReInstallX file.");
        _gcm = key.FileCipher(h[8..]);
        var body = _in.Length - SealedFormat.Header;
        const int rec = SealedFormat.Chunk + SealedFormat.Tag;
        _chunks = (body + rec - 1) / rec;
        if (_chunks == 0 || (body % rec is > 0 and < SealedFormat.Tag)) throw new InvalidDataException("The encrypted file is incomplete.");
        Length = body - _chunks * SealedFormat.Tag;
        if (Length == 0) Load(0);
    }

    private void Load(long i)
    {
        if (_current == i) return;
        const int rec = SealedFormat.Chunk + SealedFormat.Tag;
        _in.Position = SealedFormat.Header + i * rec;
        var n = _in.ReadAtLeast(_ct, _ct.Length, false);
        Span<byte> nonce = stackalloc byte[12], aad = [i == _chunks - 1 ? (byte)1 : (byte)0];
        SealedFormat.Nonce(nonce, i);
        try { _gcm.Decrypt(nonce, _ct.AsSpan(0, n - 16), _ct.AsSpan(n - 16, 16), _plain.AsSpan(0, n - 16), aad); }
        catch (Exception e) when (e is AuthenticationTagMismatchException or ArgumentException) { _current = -1; throw new InvalidDataException("The encrypted file is damaged or was changed."); }
        _current = i;
    }

    public override int Read(Span<byte> buffer)
    {
        if (Position >= Length || buffer.Length == 0) return 0;
        Load(Position / SealedFormat.Chunk);
        var off = (int)(Position % SealedFormat.Chunk);
        var n = (int)Math.Min(Math.Min(buffer.Length, SealedFormat.Chunk - off), Length - Position);
        _plain.AsSpan(off, n).CopyTo(buffer);
        Position += n;
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => Length + offset };
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length { get; }
    public override long Position { get; set; }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) { _gcm.Dispose(); _in.Dispose(); } base.Dispose(disposing); }
}
