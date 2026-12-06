using FinTeczka.Application.Abstractions;
using Microsoft.AspNetCore.Identity;

namespace FinTeczka.Infrastructure.Security;

/// <summary>Hashowanie haseł algorytmem ASP.NET Core Identity (PBKDF2-HMAC-SHA512, 100k iteracji, sól).</summary>
public sealed class IdentityPasswordHasher : IPasswordHasher
{
    private readonly PasswordHasher<object> _hasher = new();
    private static readonly object User = new();

    public string Hash(string password) => _hasher.HashPassword(User, password);

    public bool Verify(string hash, string password, out bool needsRehash)
    {
        needsRehash = false;
        if (string.IsNullOrEmpty(hash))
        {
            return false;
        }

        var result = _hasher.VerifyHashedPassword(User, hash, password);
        needsRehash = result == PasswordVerificationResult.SuccessRehashNeeded;
        return result != PasswordVerificationResult.Failed;
    }
}
