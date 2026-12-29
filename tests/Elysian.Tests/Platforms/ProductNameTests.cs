namespace Elysian.Tests.Platforms
{
    /// <summary>
    /// What a product is called, and the domain its sites live under, are configuration: a host says them
    /// (PlatformDomains:Domains:{platform}), and nothing in this package does. Renaming the local-business
    /// product is then a setting, a Worker's route and the marketing copy, with nothing here to find and
    /// change. (docs/plans/local-shops.md in the platform repo, "Where the name and the domain live".)
    /// </summary>
    public class ProductNameTests
    {
        private static readonly string[] Names = ["basket" + "nice"];

        [Fact]
        public void The_local_business_products_name_appears_nowhere_in_the_package()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Elysian.csproj")))
            {
                dir = dir.Parent;
            }
            Assert.NotNull(dir);

            var found = Directory.EnumerateFiles(Path.Combine(dir.FullName, "src"), "*.cs", SearchOption.AllDirectories)
                .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                .Where(file => Names.Any(name => File.ReadAllText(file).Contains(name, StringComparison.OrdinalIgnoreCase)))
                .Select(file => Path.GetRelativePath(dir.FullName, file))
                .ToList();

            Assert.Empty(found);
        }
    }
}
