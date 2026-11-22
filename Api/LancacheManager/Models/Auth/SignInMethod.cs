namespace LancacheManager.Models;

/// <summary>
/// How an account session signed in: with the account's password, or through an external sign-in
/// (single sign-on). A sign-in mode change ends the sessions whose method the new mode refuses.
/// </summary>
public enum SignInMethod
{
    Password,
    External
}
