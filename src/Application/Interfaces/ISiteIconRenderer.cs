namespace Elysian.Application.Interfaces
{
    /// <param name="Size">The side of the largest file, in pixels</param>
    /// <param name="Files">A square PNG by its side in pixels, for each size the upload was large enough for</param>
    public sealed record SiteIconFiles(int Size, IReadOnlyDictionary<int, byte[]> Files);

    /// <summary>
    /// Turns an uploaded picture into the files a site uses as its icon: square, in the sizes a browser tab, a
    /// search result and a phone's home screen ask for, never enlarged, with its transparency kept and
    /// everything else about the upload dropped.
    /// </summary>
    public interface ISiteIconRenderer
    {
        /// <exception cref="Exceptions.CustomValidationException">
        /// The upload isn't a PNG, JPEG or WebP image or an .ico file holding one, isn't close to square, or is too small to use
        /// </exception>
        Task<SiteIconFiles> RenderAsync(byte[] upload, CancellationToken cancellationToken = default);
    }
}
