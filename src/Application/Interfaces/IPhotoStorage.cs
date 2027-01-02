namespace Elysian.Application.Interfaces
{
    public interface IPhotoStorage
    {
        /// <summary>
        /// Short-lived, create/write-only SAS URL for a single original blob
        /// </summary>
        Task<Uri> CreateOriginalUploadUriAsync(string blobName, CancellationToken cancellationToken = default);
        /// <summary>
        /// Stores an original this app fetched itself. Like one a browser uploads, landing is what starts it being made ready.
        /// </summary>
        Task UploadOriginalAsync(string blobName, byte[] content, CancellationToken cancellationToken = default);
        Task<Stream> OpenOriginalAsync(string blobName, CancellationToken cancellationToken = default);
        Task DeleteOriginalAsync(string blobName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes every original under <paramref name="prefix"/>, e.g. "friend/" for one tenant's
        /// </summary>
        /// <returns>How many were deleted</returns>
        Task<int> DeleteOriginalsAsync(string prefix, CancellationToken cancellationToken = default);

        /// <summary>
        /// A read-only link to one original that stops working after <paramref name="lifetime"/>
        /// </summary>
        Task<Uri> CreateOriginalDownloadUriAsync(string blobName, TimeSpan lifetime, CancellationToken cancellationToken = default);

        /// <summary>
        /// Uploads an optimized variant with long-lived immutable cache headers
        /// </summary>
        Task UploadVariantAsync(string blobName, byte[] content, string contentType, CancellationToken cancellationToken = default);
        Task DeleteVariantsAsync(string prefix, CancellationToken cancellationToken = default);

        /// <summary>
        /// Names of the variants under <paramref name="prefix"/>, from one listing (nothing is downloaded)
        /// </summary>
        Task<IReadOnlySet<string>> ListVariantsAsync(string prefix, CancellationToken cancellationToken = default);

        /// <summary>
        /// Copies every file under one folder, originals and variants, to the names given for them. Both folders
        /// are whole ones that end with a slash. Copying again writes over what is there.
        /// </summary>
        /// <param name="rename">A file's new name, which must be in <paramref name="toFolder"/></param>
        /// <returns>How many were copied</returns>
        Task<int> CopyFolderAsync(string fromFolder, string toFolder, Func<string, string> rename, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        /// <summary>
        /// Public (CDN) URL for a path inside the variants container
        /// </summary>
        string GetPublicUrl(string blobPath);
    }
}
