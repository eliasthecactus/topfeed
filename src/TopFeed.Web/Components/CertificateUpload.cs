using Microsoft.AspNetCore.Components.Forms;

namespace TopFeed.Web.Components;

/// <summary>Files with certificates and keys, chosen in the browser.</summary>
public static class CertificateUpload
{
    private const long MaxUpload = 512 * 1024;

    /// <summary>The chosen file, or none when the user emptied the selection.</summary>
    public static IBrowserFile? Picked(InputFileChangeEventArgs e) => e.FileCount > 0 ? e.File : null;

    public static async Task<byte[]> ReadAsync(IBrowserFile file)
    {
        if (file.Size > MaxUpload) throw new InvalidOperationException($"\"{file.Name}\" is too large (at most 512 KB).");
        await using var stream = file.OpenReadStream(MaxUpload);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
