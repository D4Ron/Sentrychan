using Sentrychan.Core.Vault;

namespace Sentrychan.Tests;

public sealed class VaultRootTests : IDisposable
{
    private readonly string _library = Directory.CreateTempSubdirectory("sentrychan-lib-").FullName;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "sentrychan-data");

    public void Dispose() => Directory.Delete(_library, recursive: true);

    [Fact]
    public void The_vault_lives_in_the_library_cache_folder()
    {
        Assert.Equal(Path.Combine(_library, ".cache"), VaultService.DefaultRoot(_library, _data));
    }

    [Fact]
    public void Without_a_usable_library_the_vault_lives_in_the_data_directory()
    {
        var expected = Path.Combine(_data, "cache", "store");
        Assert.Equal(expected, VaultService.DefaultRoot(null, _data));
        Assert.Equal(expected, VaultService.DefaultRoot(Path.Combine(_library, "missing"), _data));
    }
}
