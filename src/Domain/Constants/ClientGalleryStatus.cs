namespace Elysian.Domain.Constants
{
    public enum ClientGalleryStatus
    {
        /// <summary>
        /// Being prepared: nothing of it answers on the public site
        /// </summary>
        Draft,
        Published,

        /// <summary>
        /// Kept by the photographer but closed to visitors, who are told it is no longer available
        /// </summary>
        Archived
    }

    public enum ClientGallerySetVisibility
    {
        Public,

        /// <summary>
        /// Only for the client the gallery was made for. Nobody is shown these until clients can prove who they are.
        /// </summary>
        ClientOnly,
        Hidden
    }

    public enum ClientGalleryMediaStatus
    {
        /// <summary>
        /// Row created and an upload link issued; the file may not be in storage yet
        /// </summary>
        Uploading,
        Processing,
        Ready,
        Failed
    }

    public static class ClientGalleryMediaTypes
    {
        public const string Photo = "Photo";
    }
}
