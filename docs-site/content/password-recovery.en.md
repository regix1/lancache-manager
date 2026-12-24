# Password Recovery { #password-recovery }

Use this procedure when the **main administrator** password was forgotten. You need shell access to the machine that runs LANCache Manager.

!!! danger "Do not delete recovery files"

    Do not delete the database or `/data/security/api_key.txt` to recover a password. Deleting the API key only creates a different installation key; it does not reset any account password.

The reset:

- keeps the account, settings, downloads, and database;
- changes only the main administrator's password;
- signs that account out of every existing session;
- clears a sign-in lockout caused by failed attempts.

It cannot reset another account.

If a database upgrade runs after the restart, the recovery script waits for it to finish; if the upgrade fails, the script exits and tells you to open LANCache Manager in your browser to see the reason.

## Docker Compose

LANCache Manager places a recovery script in the persistent data folder every time the container starts. The host only needs Docker; `curl`, `jq`, and the app's published port are handled inside the container. The API key is never placed in the command.

With the supplied Compose file, use one of these two forms. Both restart the container.

### Finish in the browser

1. Run the script. It opens a recovery window that closes one hour after the restart:

    ```bash
    ./data/scripts/reset-main-admin-password.sh
    ```

2. Open LANCache Manager in your browser. The setup screen opens.
3. Enter the main administrator's **Username**, a new **Password**, **Confirm Password**, and the **API key**.
4. Click **Save password**.

The new password is saved, and this browser is signed in as the main administrator.

### Finish from the command line

1. Put the new password in a shell variable. In Bash, this command reads it without showing it or keeping it in the history. Type the password and press Enter:

    ```bash
    read -rs NEW_PASSWORD
    ```

2. Run the script with the main administrator's username in place of `admin`, and pipe the password in:

    ```bash
    printf %s "$NEW_PASSWORD" | ./data/scripts/reset-main-admin-password.sh --username admin --password-stdin
    ```

The script prints `Password reset. Sign in with the new password.`

The password is never taken as an argument, because a command line is kept in shell history and is readable in the process list.

### Password rules

The new password must:

- be 12 to 256 characters long;
- use at least three of these four groups: lowercase letters, uppercase letters, digits, and other characters;
- not be the same as the username.

## A different container name

The default container name is `lancache-manager`. Pass the actual name when it differs.

Browser form:

```bash
./data/scripts/reset-main-admin-password.sh --container my-lancache-manager
```

Command form:

```bash
printf %s "$NEW_PASSWORD" | ./data/scripts/reset-main-admin-password.sh --container my-lancache-manager --username admin --password-stdin
```

## Unraid or a custom data path

1. Open a host terminal and find the host folder mapped to `/data` in the container configuration.
2. Run the script from its `scripts` subfolder, in one of the two forms.

    Browser form:

    ```bash
    /path/mapped/to/data/scripts/reset-main-admin-password.sh
    ```

    Command form:

    ```bash
    printf %s "$NEW_PASSWORD" | /path/mapped/to/data/scripts/reset-main-admin-password.sh --username admin --password-stdin
    ```

Add `--container NAME` to either form if the container is not named `lancache-manager`.

## The script is missing

The script is installed when a current container image starts.

1. Pull the image and recreate the container. This does not delete data stored in the `/data` mount:

    ```bash
    docker compose pull
    docker compose up -d
    ```

2. Run either form from [Docker Compose](#docker-compose).

### `/data` is a named Docker volume

A named volume has no host folder to run the script from. Run it inside the container instead.

1. Restart the container:

    ```bash
    docker restart lancache-manager
    ```

2. Run the installed script in one of the two forms.

    Browser form, with `-it`:

    ```bash
    docker exec -it lancache-manager /data/scripts/reset-main-admin-password.sh
    ```

    Command form, with `-i` and no TTY because the password is piped in:

    ```bash
    printf %s "$NEW_PASSWORD" | docker exec -i lancache-manager /data/scripts/reset-main-admin-password.sh --username admin --password-stdin
    ```

## Bare-metal or source installation

This mode requires `curl` and `jq` on the machine.

1. Place the supplied `scripts/reset-main-admin-password.sh` in the data directory's `scripts` folder.
2. Restart LANCache Manager. The restart starts the one-hour recovery window, but it does not show the recovery screen by itself.
3. Run the script in one of the two forms. Change the URL if the app listens elsewhere.

    Browser form:

    ```bash
    /path/to/data/scripts/reset-main-admin-password.sh --local --url http://127.0.0.1:8080
    ```

    Command form:

    ```bash
    printf %s "$NEW_PASSWORD" | /path/to/data/scripts/reset-main-admin-password.sh --local --url http://127.0.0.1:8080 --username admin --password-stdin
    ```

## Single sign-on owner { #single-sign-on-owner }

Use this when the owner signs in only through single sign-on and has no local password, for example after an environment login fell back to **API key, username and password**. The owner's username is generated from the provider's issuer and account ID. It starts with `oidc-`.

1. Read the username from the app's PostgreSQL database with any PostgreSQL client. The app does not log it when it creates the account, and an owner who cannot sign in has no screen that shows it:

    ```sql
    SELECT "Username" FROM "UserAccounts" WHERE "IsMainAdmin";
    ```

2. Follow the section above that matches your installation, and use the `oidc-` username. Both forms accept it.
3. Sign in with that username and the new password.

The owner now has a local password. In `Oidc` and `ApiKeyOidc` modes that password works on `POST /api/auth/login`, as described in [Signing in from a script](api-reference.md#signing-in-from-a-script).

To set the password from your own tool, run the script without a username to open the recovery window. Then call `POST /api/account-setup/recover-main-admin` with `username`, a new `password` and `apiKey` in the JSON body.

## Fix a failed reset

| Response | Cause | Fix |
|---|---|---|
| `401` or `apiKeyRequired` | The API key in the data directory could not authenticate the request. | Confirm that the script is inside the same data directory the running app uses. |
| `403` or `recoveryWindowClosed` | The one-hour recovery window is closed. | Run the host-side script again so it restarts the container. Restart a bare-metal installation before using `--local`. |
| `404` or `mainAdminNotFound` | The username does not belong to the main administrator. | Enter the main administrator's username. This recovery cannot reset another account. |
| `400` | The username or password failed the [password rules](#password-rules). | Read the response. It states which rule failed. |
| `429` | Too many recovery attempts were sent from the same address. | Wait one minute, then try again. |
