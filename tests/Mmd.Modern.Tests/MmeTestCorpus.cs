using Xunit;

namespace Mmd.Modern.Tests;

internal static class MmeTestCorpus
{
    public static string RequireDirectory()
    {
        string? directory = Environment.GetEnvironmentVariable("MMD_MME_CORPUS");
        if (!Directory.Exists(directory))
            Assert.Skip("Set MMD_MME_CORPUS to an existing MME effect corpus directory.");
        return directory;
    }
}
