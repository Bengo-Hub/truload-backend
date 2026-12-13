using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;
using TruLoad.Backend.Models.Prosecution;
using TruLoad.Backend.Services.Interfaces.Infrastructure;

namespace TruLoad.Backend.Services.Implementations.Prosecution;

/// <summary>
/// Saved signatures for drivers, vehicle owners and officers, plus signature images captured for
/// a single document. Images go to private blob storage and are only read back through
/// authenticated endpoints. A saved signature is replaced or hard deleted on request; a signed
/// document always holds its own copy (<see cref="CopyToDocumentAsync"/>).
/// </summary>
public class SignatureService
{
    /// <summary>Largest accepted signature image. A pad PNG is usually 5 to 40 KB.</summary>
    public const int MaxSignatureBytes = 512 * 1024;

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly TruLoadDbContext _context;
    private readonly IBlobStorageService _blobs;
    private readonly ILogger<SignatureService> _logger;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;

    public SignatureService(TruLoadDbContext context, IBlobStorageService blobs, ILogger<SignatureService> logger,
        Microsoft.Extensions.Caching.Memory.IMemoryCache cache)
    {
        _context = context;
        _blobs = blobs;
        _logger = logger;
        _cache = cache;
    }

    /// <summary>
    /// The officer to print under a document's signature line: their name and saved signature.
    /// The signature row is read on every call, so a replaced or deleted signature shows at once.
    /// The image bytes are cached by blob path; a replacement is stored under a new path, so the
    /// cache never serves an old image.
    /// </summary>
    public async Task<TruLoad.Backend.Services.Implementations.Infrastructure.PdfDocuments.DocumentSigner?> ResolveUserSignerAsync(Guid? userId, CancellationToken ct = default)
    {
        if (userId is not { } id || id == Guid.Empty) return null;

        var name = await _context.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var path = await _context.PersonSignatures.AsNoTracking()
            .Where(s => s.OwnerType == SignatureOwnerTypes.User && s.OwnerId == id)
            .Select(s => s.BlobPath)
            .FirstOrDefaultAsync(ct);

        byte[]? image = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                image = await _cache.GetOrCreateAsync($"signature-image:{path}", async entry =>
                {
                    entry.SlidingExpiration = TimeSpan.FromHours(6);
                    entry.Size = 1;
                    return await ReadBlobAsync(path, ct);
                });
            }
            catch (Exception ex)
            {
                // A missing image never blocks a document; the line is left for a wet signature.
                _logger.LogWarning(ex, "Signature image for user {UserId} could not be read", id);
            }
        }

        return name == null && image == null ? null : new TruLoad.Backend.Services.Implementations.Infrastructure.PdfDocuments.DocumentSigner(name, image);
    }

    public Task<PersonSignature?> FindAsync(string ownerType, Guid ownerId, CancellationToken ct = default) =>
        _context.PersonSignatures.FirstOrDefaultAsync(s => s.OwnerType == ownerType && s.OwnerId == ownerId, ct);

    public async Task<Stream?> OpenAsync(string ownerType, Guid ownerId, CancellationToken ct = default)
    {
        var signature = await FindAsync(ownerType, ownerId, ct);
        if (signature == null || !await _blobs.ExistsAsync(signature.BlobPath, ct)) return null;
        return await _blobs.GetFileStreamAsync(signature.BlobPath, ct);
    }

    /// <summary>Saves or replaces a person's signature. The old image is removed after the new one is stored.</summary>
    public async Task<PersonSignature> SaveAsync(string ownerType, Guid ownerId, string signatureDataUrl, Guid userId, CancellationToken ct = default)
    {
        if (!SignatureOwnerTypes.IsValid(ownerType))
            throw new ArgumentException("Unknown signature owner type.");

        var bytes = DecodePng(signatureDataUrl);
        var (path, checksum, _) = await StoreAsync(bytes, $"signatures/{ownerType}/{ownerId}", ct);

        var existing = await FindAsync(ownerType, ownerId, ct);
        var oldPath = existing?.BlobPath;
        if (existing == null)
        {
            existing = new PersonSignature { OwnerType = ownerType, OwnerId = ownerId };
            _context.PersonSignatures.Add(existing);
        }
        existing.BlobPath = path;
        existing.Sha256 = checksum;
        existing.MimeType = "image/png";
        existing.CapturedByUserId = userId;
        existing.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);

        if (oldPath != null && oldPath != path)
            await DeleteBlobQuietlyAsync(oldPath, ct);
        return existing;
    }

    /// <summary>Hard deletes a saved signature: the row and the image. Signed documents keep their own copies.</summary>
    public async Task<bool> DeleteAsync(string ownerType, Guid ownerId, CancellationToken ct = default)
    {
        var existing = await FindAsync(ownerType, ownerId, ct);
        if (existing == null) return false;
        _context.PersonSignatures.Remove(existing);
        await _context.SaveChangesAsync(ct);
        await DeleteBlobQuietlyAsync(existing.BlobPath, ct);
        return true;
    }

    /// <summary>
    /// Resolves the signature to put on a document and stores a copy under the document's folder.
    /// Either the person's saved signature (useSaved) or a freshly drawn one (dataUrl), which is also
    /// saved to the person's profile when asked. Returns the copy's blob path.
    /// </summary>
    public async Task<string> CopyToDocumentAsync(
        string? ownerType, Guid? ownerId, bool useSaved, string? dataUrl, bool saveToProfile,
        string documentFolder, Guid userId, CancellationToken ct = default)
    {
        byte[] bytes;
        if (useSaved)
        {
            if (ownerType == null || !ownerId.HasValue)
                throw new InvalidOperationException("There is no saved signature to use for this person.");
            await using var stream = await OpenAsync(ownerType, ownerId.Value, ct)
                ?? throw new InvalidOperationException("There is no saved signature to use for this person. Please sign on the pad.");
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            bytes = buffer.ToArray();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(dataUrl))
                throw new ArgumentException("A signature is required.");
            bytes = DecodePng(dataUrl);
            if (saveToProfile && ownerType != null && ownerId.HasValue)
                await SaveAsync(ownerType, ownerId.Value, dataUrl, userId, ct);
        }

        var (path, _, _) = await StoreAsync(bytes, documentFolder, ct);
        return path;
    }

    public async Task<byte[]?> ReadBlobAsync(string? path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !await _blobs.ExistsAsync(path, ct)) return null;
        await using var stream = await _blobs.GetFileStreamAsync(path, ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    /// <summary>Decodes a PNG data URL (data:image/png;base64,...) and checks it really is a small PNG.</summary>
    public static byte[] DecodePng(string dataUrl)
    {
        var comma = dataUrl.IndexOf(',');
        var header = comma > 0 ? dataUrl[..comma] : string.Empty;
        if (comma <= 0 || !header.StartsWith("data:image/png", StringComparison.OrdinalIgnoreCase)
            || !header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The signature must be a PNG image.");

        var payload = dataUrl[(comma + 1)..];
        if (payload.Length > MaxSignatureBytes * 4 / 3 + 4)
            throw new ArgumentException("The signature image is too large.");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(payload); }
        catch (FormatException) { throw new ArgumentException("The signature image could not be read."); }

        if (bytes.Length > MaxSignatureBytes || bytes.Length < PngMagic.Length || !bytes.AsSpan(0, PngMagic.Length).SequenceEqual(PngMagic))
            throw new ArgumentException("The signature must be a PNG image.");
        return bytes;
    }

    private async Task<(string Path, string Checksum, long Size)> StoreAsync(byte[] bytes, string folder, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes);
        return await _blobs.SaveAsync(stream, $"{Guid.NewGuid():N}.png", folder, ct);
    }

    private async Task DeleteBlobQuietlyAsync(string path, CancellationToken ct)
    {
        try { await _blobs.DeleteAsync(path, ct); }
        catch (Exception ex)
        {
            // The row is already gone, so the image is unreachable; log it for cleanup.
            _logger.LogWarning(ex, "Could not delete signature image {Path}", path);
        }
    }
}
