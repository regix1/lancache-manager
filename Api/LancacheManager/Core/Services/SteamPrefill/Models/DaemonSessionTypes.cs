using System.Text.Json.Serialization;

namespace LancacheManager.Core.Services.SteamPrefill;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DaemonSessionStatus
{
    Active,
    Canceled,
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DaemonSessionHealth
{
    Running,
    Stalled,
    NeedsSignIn,
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DaemonAuthState
{
    NotAuthenticated,
    LoggingIn,
    UsernameRequired,
    PasswordRequired,
    TwoFactorRequired,
    SteamGuardRequired,
    DeviceConfirmationRequired,
    AuthorizationUrlRequired,
    Authenticated
}
