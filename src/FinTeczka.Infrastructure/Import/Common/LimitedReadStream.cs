using System.IO.Compression;
using FinTeczka.Domain.Common;

namespace FinTeczka.Infrastructure.Import.Common;

/// <summary>
/// Strumień tylko do odczytu z twardym limitem bajtów: rozpakowany wpis ZIP (XLSX, plik Portfolio Performance) nie może wyczerpać
/// pamięci serwera - deflate kompresuje nawet 1000:1, a rozmiar z nagłówka ZIP podaje autor pliku.
/// </summary>
public sealed class LimitedReadStream(Stream inner, long maxBytes, string what) : Stream
{
    public const long DefaultMaxBytes = 200L * 1024 * 1024;

    private long _read;

    public static Stream Open(ZipArchiveEntry entry, string what, long maxBytes = DefaultMaxBytes) =>
        entry.Length > maxBytes ? throw TooLarge(what, maxBytes) : new LimitedReadStream(entry.Open(), maxBytes, what);

    public override int Read(byte[] buffer, int offset, int count) => Counted(inner.Read(buffer, offset, count));

    public override int Read(Span<byte> buffer) => Counted(inner.Read(buffer));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Counted(await inner.ReadAsync(buffer, cancellationToken));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Counted(int read)
    {
        _read += read;
        return _read > maxBytes ? throw TooLarge(what, maxBytes) : read;
    }

    private static DomainException TooLarge(string what, long maxBytes) =>
        new($"{what}: rozpakowane dane przekraczają {maxBytes / 1024 / 1024} MB - plik odrzucony.");

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
