using System.Security.Cryptography;
using FinTeczka.Application.Abstractions;
using Microsoft.AspNetCore.DataProtection;

namespace FinTeczka.Web.Services;

/// <summary>Sekrety w bazie szyfrowane kluczami ASP.NET Data Protection (katalog keys obok bazy) - sama kopia bazy ich nie ujawnia.</summary>
public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    public string Protect(string purpose, string plaintext) => provider.CreateProtector(purpose).Protect(plaintext);

    public string? Unprotect(string purpose, string protectedText)
    {
        try
        {
            return provider.CreateProtector(purpose).Unprotect(protectedText);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
