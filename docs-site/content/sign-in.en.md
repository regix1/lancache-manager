# Access and sign-in { #sign-in }

This page explains how to choose, set up, and change the way users sign in to LANCache Manager. It is for admins who are installing the app, confirming access after an upgrade, or connecting single sign-on.

On first run, you choose how users sign in. An upgraded install asks you to confirm the choice once. Your accounts, cache, and prefill settings are kept, unless you choose **Unauthenticated**, which deletes every account. Change the mode later at **Users → Sign-in → Change**.

## The five modes

| Mode | Users enter | Good for |
|---|---|---|
| **Username and password** | Username and password | Most setups |
| **API key, username and password** | API key, then username and password | An extra check on the sign-in screen |
| **API key and single sign-on** | API key, then a single sign-on account | An extra check with an outside provider |
| **Single sign-on** | A single sign-on account | Google, GitHub, Microsoft, Apple, or OpenID Connect |
| **Unauthenticated** | Nothing | A trusted LAN only |

- **Unauthenticated** lets anyone who can reach the app use its management features.
- **Switching to Unauthenticated deletes every account.** The app first asks you to confirm and shows how many accounts it will delete. To turn sign-in back on, you create a new admin account.
- Single sign-on works over plain HTTP with an OpenID Connect provider or GitHub that accepts an `http://` callback address. Google and Microsoft need HTTPS except on localhost, and Apple needs an HTTPS domain.
- Password and API key modes work over plain HTTP. Use HTTPS on any network you do not trust, so passwords and session cookies are not sent in the clear.

### Set the mode from the environment

Set `Security__SignInMode` in the Compose file to fix the mode. The mode picker is then read-only, and first-run setup works like this:

| `Security__SignInMode` | Access step of first-run setup |
|---|---|
| `Password` or `ApiKeyPassword` | Skipped. The database and first-account steps still run. |
| `Unauthenticated` | Skipped. Each start deletes every account, including one an environment login allows. No first account is created. If sign-in is turned back on while that login's variables are still set, that user's next sign-in creates the account again. |
| `Oidc` or `ApiKeyOidc` | Shown read-only. The owner signs in there through the environment login. |

What happens after you remove `Security__SignInMode` and restart depends on the saved mode:

| Saved mode | Result |
|---|---|
| None | The access step comes back. |
| `Unauthenticated`, and accounts exist | No account is deleted. The access step asks you to choose the mode. |
| Any other saved mode | The app uses the saved mode. The access step does not come back. |

A mode is saved when you finish the access step, change the mode on the **Users** page, or sign in as the owner through an environment login. The values and names are in [Sign-in from environment variables](configuration-reference.md#sign-in-environment).

### Default before you choose

Without `Security__SignInMode`, and until a mode is saved, the `Security__EnableAuthentication` compose variable picks the default:

| Value | Default mode |
|---|---|
| `true` (built-in default) | **API key, username and password** |
| `false` | **Unauthenticated** |

Once you save a mode, the variable no longer changes it.

!!! note "The API key always works"
    The key belongs to the primary administrator, or to whoever runs the installation while sign-in is off. It stays valid for ownership and recovery in every mode. Only the two API key modes ask for it at sign-in.

    ```bash
    docker exec lancache-manager cat /data/security/api_key.txt
    ```

### Replace the API key

The primary administrator can replace the key with **Regenerate** at **Management → Settings**. The old key stops working at once.

!!! warning "Regenerating the key also resets access"
    - Every connected device and guest is signed out.
    - The saved Steam, Xbox, and Epic sign-ins and the stored Steam Web API key are cleared.
    - Every other user account is deleted. The primary administrator keeps its username and password.

## Single sign-on

There is no central sign-in service. You register an application with each provider and paste its details into the app. You can connect several providers at once.

| Provider | You need |
|---|---|
| Google | Client ID and client secret |
| GitHub | Client ID and client secret |
| Microsoft | Application (client) ID, client secret, and directory (tenant) ID |
| Apple | Services ID, Team ID, Key ID, and the `.p8` key |
| Other (OpenID Connect) | HTTP or HTTPS issuer URL, client ID, and client secret |

- **Microsoft:** use the tenant GUID, or `consumers` for personal accounts. The values `common` and `organizations` are rejected.
- **Apple:** the app creates Apple's client secret for you. Apple needs an HTTPS domain and rejects localhost and IP addresses.

### Callback addresses

Check these requirements before you register the app with a provider:

- Over plain HTTP, the provider must accept an `http://` callback URL. Many self-hosted OpenID Connect providers do. Google and Microsoft accept one only on localhost, and Apple never does.
- Over plain HTTP, the sign-in code and the provider's keys cross your network unencrypted. Use HTTPS on any network you do not trust.
- The domain does not have to be public. A name that only resolves on your LAN or VPN is enough.
- A provider with a self-signed or private certificate: put the CA certificate that signed it, in PEM form with a `.crt` file name, in `/data/certs/`, then restart the container. The app adds it to the trusted roots, and the public roots stay trusted.
- Behind a reverse proxy that ends TLS, list the proxy in `Security__KnownProxyNetworks` and pass the `X-Forwarded-Proto` header and the original `Host` header (`proxy_set_header X-Forwarded-Proto $scheme;` and `proxy_set_header Host $host;` in nginx). The callback URL is built from that scheme and host.
- Set `Security__ForceSecureCookies=true` only when every user opens LANCache Manager over HTTPS. It [blocks sign-in over plain HTTP](reverse-proxy.md#before-you-start).

### Set it up in the app

1. Open the app at the address users will use to reach it. The callback URLs are built from that address.
2. On first run, or at **Users → Sign-in → Change**, choose **Single sign-on** or **API key and single sign-on**, then continue.
3. Enter the installation API key. If the app asks, also sign in as the primary administrator.
4. Select the provider.
5. Copy the **Sign-in callback URL** and the **Test callback URL** into the provider's application registration. You never open them yourself.
6. Enter the provider's details from the table above.
7. Click **Test connection** and sign in with the account that should belong to the primary administrator.

If the test passes, that account is linked to the primary administrator and the settings go live. If it fails, the current sign-in settings stay in place.

### Set it up from the environment

Set the provider's fields as `Security__` variables instead of pasting them into the app. The full list, including the `*File` form for secrets, is in [Sign-in from environment variables](configuration-reference.md#sign-in-environment).

- A field set by environment wins over the value saved in the UI and cannot be edited there.
- An `Oidc` or `ApiKeyOidc` mode with no valid login falls back to **API key, username and password**, never to **Unauthenticated**.

### Allowing other users { #allowing-other-users }

You allow users by their account ID from the provider, not by email address or display name.

1. In the provider's form, open **Advanced settings**. If the provider is already connected, click **Enter new credentials** first.
2. Enter the account IDs in **Allowed subjects (optional)**, one per line. For a connected provider the box shows the stored list. Your edited list replaces it, so keep every user who should have access. An unchanged list stays, unless you enter a different issuer URL or tenant ID.
3. Click **Test connection** and complete the sign-in.

| Provider | ID format |
|---|---|
| Google | Subject ID (the `sub` claim) |
| GitHub | Numeric account ID |
| Microsoft | `tenant GUID:object GUID` |
| Apple | Subject ID (the `sub` claim) |
| Other (OpenID Connect) | Subject ID (the `sub` claim) |

## Switching modes

Switching to another mode ends the sessions that the new mode refuses:

| Session | What happens |
|---|---|
| Password session of any account except the primary administrator | Ends when single sign-on becomes the only way in. |
| Single sign-on session | Ends when single sign-on is turned off. |
| Password session of the primary administrator | Stays, because that account can always sign in with its password. |
| Single sign-on session of the primary administrator | Stays while an owner subject is set. |
| The session that saves the change | Stays signed in. |
| A session created before version 1.10.7 | Ends when single sign-on becomes the only way in, and also when the account has no password and may no longer sign in. The primary administrator's session stays. To end it otherwise, select it in the **Users** list and choose **Revoke**. |

- When the change needs a test sign-in, the sessions end once that test succeeds.
- The mode does not have to change: taking a person off **Allowed subjects**, or removing the provider they sign in with, ends their single sign-on sessions too.
- Switching to **Unauthenticated** deletes every account and its sessions.
- Picking any sign-in mode ends shared unauthenticated access right away.
- An account created through single sign-on has no password yet. Set one before you switch to a password mode.

### Locked out by single sign-on

If an environment login fell back to **API key, username and password** and the owner has no local password, follow the numbered steps in [Password Recovery](password-recovery.md#single-sign-on-owner).

Otherwise, recover access from the host:

1. Restart the container:

    ```bash
    docker restart lancache-manager
    ```

2. Run the recovery script. It opens a recovery window that closes one hour after the restart:

    ```bash
    docker exec -it lancache-manager /scripts/reset-main-admin-password.sh
    ```

3. Open LANCache Manager in the browser.
4. Enter the primary administrator's existing **Username**, a new **Password**, **Confirm Password**, and the **API key**.
5. Click **Save password**.

You are then signed in as the primary administrator and can change the sign-in method at **Users → Sign-in → Change**. Full steps are in [Password Recovery](password-recovery.md).
