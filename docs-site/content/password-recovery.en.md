# Password Recovery { #password-recovery }

Use this procedure when the **main administrator** password was forgotten. You need shell access to the machine that runs LANCache Manager.

If you know the current password, change it on the **Users** page instead (open your own row and choose **More actions → Change password**).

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

The recovery script is part of the container image. The host only needs Docker; `curl`, `jq`, and the app's published port are handled inside the container. The API key is never placed in the command.

These commands work with the supplied Compose file, on Unraid, and with any data path. Use one of the two forms. Both start with a restart, because recovery is possible only in the first hour after the container starts.

### Finish in the browser

1. Restart the container:

    ```bash
    docker restart lancache-manager
    ```

2. Run the script. It opens a recovery window that closes one hour after the restart:

    ```bash
    docker exec -it lancache-manager /scripts/reset-main-admin-password.sh
    ```

3. Open LANCache Manager in your browser. The setup screen opens.
4. Enter the main administrator's **Username**, a new **Password**, **Confirm Password**, and the **API key**.
5. Click **Save password**.

The new password is saved, and this browser is signed in as the main administrator.

### Finish from the command line

1. Put the new password in a shell variable. In Bash, this command reads it without showing it or keeping it in the history. Type the password and press Enter:

    ```bash
    read -rs NEW_PASSWORD
    ```

2. Restart the container:

    ```bash
    docker restart lancache-manager
    ```

3. Run the script with the main administrator's username in place of `admin`, and pipe the password in. Use `-i` without `-t`, because the password does not come from a terminal:

    ```bash
    printf %s "$NEW_PASSWORD" | docker exec -i lancache-manager /scripts/reset-main-admin-password.sh --username admin --password-stdin
    ```

The script prints `Password reset. Sign in with the new password.`

The password is never taken as an argument, because a command line is kept in shell history and is readable in the process list.

### Password rules

The new password must:

- be 12 to 256 characters long;
- use at least three of these four groups: lowercase letters, uppercase letters, digits, and other characters;
- not be the same as the username.

## A different container name

The default container name is `lancache-manager`. `docker ps` lists the name of each running container. Put the actual name in both commands when it differs.

Browser form:

```bash
docker restart my-lancache-manager
docker exec -it my-lancache-manager /scripts/reset-main-admin-password.sh
```

Command form:

```bash
docker restart my-lancache-manager
printf %s "$NEW_PASSWORD" | docker exec -i my-lancache-manager /scripts/reset-main-admin-password.sh --username admin --password-stdin
```

## The script is missing

If Docker answers that `/scripts/reset-main-admin-password.sh` does not exist, the image is older than the script.

1. Pull the image and recreate the container. This does not delete data stored in the `/data` mount:

    ```bash
    docker compose pull
    docker compose up -d
    ```

2. Run either form from [Docker Compose](#docker-compose).

Earlier versions copied the script into the data folder, where the app's own user can change it. The container removes that copy when it starts. Use the commands above instead.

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
| `401` or `apiKeyRequired` | The API key in the data directory could not authenticate the request. | For a source installation, confirm that the script is inside the same data directory the running app uses. |
| `403` or `recoveryWindowClosed` | The one-hour recovery window is closed. | Restart the container, then run the script again. Restart a bare-metal installation before using `--local`. |
| `404` or `mainAdminNotFound` | The username does not belong to the main administrator. | Enter the main administrator's username. This recovery cannot reset another account. |
| `400` | The username or password failed the [password rules](#password-rules). | Read the response. It states which rule failed. |
| `429` | Too many recovery attempts were sent from the same address. | Wait one minute, then try again. |
