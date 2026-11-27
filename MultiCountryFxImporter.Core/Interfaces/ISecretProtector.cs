namespace MultiCountryFxImporter.Core.Interfaces;

/// <summary>Encrypts secrets stored in the import configuration (shared key ring for API and Worker).</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);

    /// <exception cref="System.Security.Cryptography.CryptographicException">The key ring cannot decrypt the value.</exception>
    string Unprotect(string protectedValue);
}
