using Microsoft.AspNetCore.Identity;

namespace OpenSite.Server;

public static class Passwords
{
    static readonly PasswordHasher<object> Hasher = new();
    static readonly object User = new();
    static readonly string Decoy = Hasher.HashPassword(User, Guid.NewGuid().ToString());

    public static string Hash(string password) => Hasher.HashPassword(User, password);

    /// <summary>Takes the same time whether or not the account exists.</summary>
    public static bool Verify(string? hash, string password)
    {
        var ok = Hasher.VerifyHashedPassword(User, hash ?? Decoy, password) != PasswordVerificationResult.Failed;
        return ok && hash is not null;
    }

    public static string? Problem(string? password, string userName) =>
        password is null || password.Length < 12 ? "Use at least 12 characters."
        : password.Length > 256 ? "Use at most 256 characters."
        : userName.Length > 2 && password.Contains(userName, StringComparison.OrdinalIgnoreCase) ? "The password must not contain the user name."
        : password.Distinct().Count() < 5 ? "Use a less repetitive password."
        : null;
}
