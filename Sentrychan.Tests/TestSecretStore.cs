using System.Runtime.CompilerServices;
using Sentrychan.Core.Secrets;

namespace Sentrychan.Tests;

/// <summary>
/// Everything that seals a secret does so under a key held in memory while the tests run. The
/// machine's own store isn't theirs to write to, and a build server has none — which is what kept
/// the vault tests, and with them the Mac and Linux builds, failing.
/// </summary>
internal static class TestSecretStore
{
    private sealed class MemoryVault : IMasterKeyVault
    {
        private byte[]? _key;
        public string Name => "memory";
        public byte[]? Read() => _key;
        public void Write(byte[] key) => _key = key;
    }

    [ModuleInitializer]
    internal static void Use() => SecretStores.Override = new KeyWrappingSecretStore(new MemoryVault());
}
