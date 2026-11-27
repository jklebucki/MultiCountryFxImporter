using Microsoft.AspNetCore.DataProtection;
using MultiCountryFxImporter.Core.Interfaces;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// ASP.NET Core Data Protection with a key ring in a directory shared by the API and the Worker
/// (by default <c>keys/</c> next to worker-schedule.json). On Windows the keys are additionally protected with DPAPI
/// for the current user; on Linux they are plain files, so the directory must be readable only by the service account.
/// Losing the key directory makes stored secrets unreadable (they have to be entered again).
/// </summary>
public sealed class DataProtectionSecretProtector : ISecretProtector
{
    public const string ApplicationName = "MultiCountryFxImporter";
    private const string Purpose = "MultiCountryFxImporter.IfsEnvironmentSecrets.v1";

    private readonly IDataProtector _protector;

    public DataProtectionSecretProtector(string keysDirectory)
    {
        KeysDirectory = Path.GetFullPath(keysDirectory);
        Directory.CreateDirectory(KeysDirectory);
        var provider = DataProtectionProvider.Create(
            new DirectoryInfo(KeysDirectory),
            builder => builder.SetApplicationName(ApplicationName));
        _protector = provider.CreateProtector(Purpose);
    }

    public string KeysDirectory { get; }

    public string Protect(string plaintext) => _protector.Protect(plaintext);

    public string Unprotect(string protectedValue) => _protector.Unprotect(protectedValue);
}
