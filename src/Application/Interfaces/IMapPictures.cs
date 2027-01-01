namespace Elysian.Application.Interfaces
{
    /// <summary>Draws a still picture of the area around a town. It is asked for once, when the area changes: no visitor's browser ever goes to a map service.</summary>
    public interface IMapPictures
    {
        bool Available { get; }

        /// <param name="area">A town, state and ZIP code. Never a street address.</param>
        /// <returns>The picture, or null when the place can't be found or the service gives no answer</returns>
        Task<byte[]?> DrawAsync(string area, int width, int height, CancellationToken cancellationToken = default);
    }
}
