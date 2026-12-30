using System.Collections.Generic;

namespace LANCommander.SDK.Models;

/// <summary>
/// How an account signs in: with a password, or with the authentication providers it is linked to.
/// A server answers with a password for names it doesn't know, so the answer never tells anyone
/// whether an account exists.
/// </summary>
public class SignInMethod
{
    /// <summary>The slugs of the providers the account is linked to, in the server's order; empty for a password.</summary>
    public List<string> Providers { get; set; } = new();

    public bool UsesPassword => Providers.Count == 0;

    public static SignInMethod Password => new();
}
