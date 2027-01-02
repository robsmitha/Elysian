namespace Elysian.Domain.Platforms
{
    /// <summary>
    /// A request that makes no sense, or would reach something real, in a site's sandbox: connecting another
    /// service, its people, its domains, its bill. It is refused there before anything else runs.
    /// </summary>
    /// <param name="what">What can't be done, as the start of a sentence: "Square can't be connected"</param>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
    public sealed class NotInSandboxAttribute(string what) : Attribute
    {
        public string What { get; } = what;

        public string Message => $"{What} in your sandbox. Switch to Live to do this.";
    }
}
