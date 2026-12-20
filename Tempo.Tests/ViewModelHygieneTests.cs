using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Tempo.Tests
{
    public class ViewModelHygieneTests
    {
        private static string RepoRoot() => Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".."));

        [Fact]
        public void ViewModels_ContainZeroConfigureAwaitFalse()
        {
            string vmDir = Path.Combine(RepoRoot(), "ViewModels");
            Assert.True(Directory.Exists(vmDir), $"ViewModels directory must exist at {vmDir}");

            var csFiles = Directory.GetFiles(vmDir, "*.cs", SearchOption.AllDirectories);
            Assert.NotEmpty(csFiles);

            foreach (string file in csFiles)
            {
                string content = File.ReadAllText(file);
                Assert.DoesNotContain("ConfigureAwait(false)", content, StringComparison.Ordinal);
            }
        }
    }
}
