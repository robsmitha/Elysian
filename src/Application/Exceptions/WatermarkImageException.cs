namespace Elysian.Application.Exceptions
{
    /// <summary>
    /// A watermark image the server kept can't be read or drawn. Nothing about the photo is wrong: the job that
    /// meets it marks the watermark's version with a problem and stops, rather than failing the photo.
    /// </summary>
    public class WatermarkImageException : Exception
    {
        public WatermarkImageException(string message)
            : base(message)
        {
        }

        public WatermarkImageException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
