# Keeping the Credential Key Apart From Your Data

Network Optimizer encrypts the secrets it stores (UniFi credentials, SSH passwords and private keys, alert-channel secrets, identity-provider client secrets, authenticator secrets) with one key per install: the credential key. By default, in Docker and in native Linux and macOS installs, that key sits in the data folder beside the database. Anyone who gets a copy of the folder gets both halves.

This guide moves the key out. It is optional, and the default is fine if your data folder and its backups are already private to you.

## What this protects

| Someone gets | Default | Key kept apart |
|---|---|---|
| A copy or backup of the data folder | Can read every saved credential | Cannot read them |
| A backup file made in the app (`.nopt`) | Can read them, unless you cleared **Include the credential key** | Cannot read them: the key is never included |
| Root or administrator access to the running host | Can read them | **Can still read them** |

The data folder stays sensitive either way. It holds your configuration, account password hashes, and the key ring that signs sign-in cookies (`keys/`). Keep it private.

## Before you start

1. **Save a copy of the key.** In **Settings - Application - Data Management**, clear **Include the credential key** under **Back Up**, then select **Download Credential Key**. Store the `nok1:...` line in a password manager, apart from your backups. If the key is lost, every saved credential is lost with it.
2. **Move the key you have. Never generate a new one for an existing install.** A new key cannot decrypt what is already saved.
3. The key file holds raw bytes, and the `nok1:...` line is a text form of them. **Do not paste that line into the key file.** To turn it back into a key file, see [Recreate the key file](#recreate-the-key-file-from-the-saved-line).

## Docker (Linux, NAS, Proxmox)

Run these as root in the folder that holds your `docker-compose.yml`. On Proxmox, that is `/opt/network-optimizer` inside the container (`pct enter <CT_ID>`).

**1. Copy the key out of the data folder.** The app runs as user ID 1654 in the container, so that user must own the file. A key only root can read stops the app from starting.

```bash
install -d -m 700 /etc/network-optimizer
install -m 400 -o 1654 -g 1654 data/.credential_key /etc/network-optimizer/credential_key
```

Use any folder that is outside `data/` and not covered by the same backup job.

**2. Point the app at it.** Add this to `docker-compose.override.yml` in the same folder (create the file if you do not have one). Docker Compose reads it automatically, unless you start the stack with `-f`: then add `-f docker-compose.override.yml` as well.

```yaml
services:
  network-optimizer:
    environment:
      - NO_CREDENTIAL_KEY_FILE=/run/secrets/credential_key
    secrets:
      - credential_key

secrets:
  credential_key:
    file: /etc/network-optimizer/credential_key
```

**3. Restart, and check that the app reads the same key.**

```bash
docker compose up -d
docker compose exec network-optimizer sha256sum /run/secrets/credential_key
sha256sum data/.credential_key
```

Both lines must show the same hash, and the app must load. Its first 8 characters are the **Key ID** the app shows with the key.

**4. Only then, delete the copy in the data folder.**

```bash
rm data/.credential_key
```

**5. Deal with your old backups.** Every backup of the data folder made before today still holds the key, as does any `.nopt` file made with the key included. Delete them once you have a new one, or keep them somewhere private.

### New installs

There is nothing to move, so create the key before the first start, then continue from step 2:

```bash
install -d -m 700 /etc/network-optimizer
head -c 64 /dev/urandom > /etc/network-optimizer/credential_key
chown 1654:1654 /etc/network-optimizer/credential_key
chmod 400 /etc/network-optimizer/credential_key
```

## Native Linux and macOS

The key is in `~/.local/share/NetworkOptimizer/.credential_key` on Linux and `~/Library/Application Support/NetworkOptimizer/.credential_key` on macOS.

1. Copy it to a folder outside that one. The account that runs Network Optimizer must own the copy, with mode `400`.
2. Add this line to `start.sh`, above the line that starts the application, with your own path:

   ```bash
   export NO_CREDENTIAL_KEY_FILE="/path/to/credential_key"
   ```

3. Restart the service and check that the app loads.
4. Delete the original.

On macOS, each run of the install script leaves a `~/network-optimizer-backup-<date>` folder. Those made before the move hold the key too.

## Windows

The MSI install already keeps the key apart from the database. The database is in the `data` folder under the install directory. The key is in the service account's profile, which only administrators can open:

```
C:\Windows\System32\config\systemprofile\AppData\Local\NetworkOptimizer\.credential_key
```

A backup of the install directory does not include it, so most people have nothing to do except save a copy of the key. Without that copy, a backup of the install directory alone cannot restore your credentials.

## Fetching the key from a vault at boot

You can also keep the key off the disk: a boot job fetches it from a password manager or secrets vault into memory, and the app reads it there. This works with any vault that has a command-line client.

- **Write the key to `/run`**, which is in memory on most Linux systems (`findmnt -T /run` should say `tmpfs`).
- **Mount the folder, not the file**, and do not use a Compose secret here. If the file does not exist yet, a secret can keep the container from starting at all.

  ```yaml
  services:
    network-optimizer:
      environment:
        - NO_CREDENTIAL_KEY_FILE=/run/network-optimizer/credential_key
      volumes:
        - /run/network-optimizer:/run/network-optimizer:ro
  ```

- **Give the app's user access.** This is the core of a fetch script, for a vault item that holds the `nok1:...` line:

  ```bash
  #!/bin/bash
  set -euo pipefail
  umask 077
  dir=/run/network-optimizer
  text=$(your-vault-command)          # prints the nok1:... line

  case "$text" in nok1:*) ;; *) echo "not a credential key" >&2; exit 1 ;; esac
  install -d -m 500 -o 1654 -g 1654 "$dir"
  printf '%s' "${text#nok1:}" | base64 -d > "$dir/.new"
  [ -s "$dir/.new" ] || { echo "empty key" >&2; exit 1; }
  chown 1654:1654 "$dir/.new" && chmod 400 "$dir/.new"
  mv -f "$dir/.new" "$dir/credential_key"
  ```

- **Run it at boot and let it retry**, for example from a systemd service with `Type=oneshot` and `Restart=on-failure`. The app can start first: with a Docker restart policy it keeps restarting until the key is there.
- **Know what you depend on.** After a reboot, Network Optimizer stays down until the vault answers. If the vault runs on the same host, this keeps the key out of backups but adds no protection against someone with root on that host.
- Keep the vault's client up to date. A server update can refuse an old client, and you would find out at the next reboot.

## Backups and restores

- With `NO_CREDENTIAL_KEY_FILE` set, no backup made in the app carries the key, even with **Include the credential key** checked. Each backup records the **Key ID** it needs.
- **To restore on a new install,** put the same key in place first, set `NO_CREDENTIAL_KEY_FILE`, then restore. A restore never replaces a key supplied this way.
- If the key does not match the backup, the restore screen names the **Key ID** it needs.

### Recreate the key file from the saved line

```bash
read -rs KEY        # paste the nok1:... line, then press Enter
printf '%s' "${KEY#nok1:}" | base64 -d > credential_key
unset KEY
sha256sum credential_key    # the first 8 characters are the Key ID
```

Then set its owner and mode as in step 1.

## If the app does not start

With `NO_CREDENTIAL_KEY_FILE` set, the app never creates a key. It stops instead, because a new key would leave every saved credential unreadable. The log names the cause:

| Log message | Cause | Fix |
|---|---|---|
| `could not be read`, with `Access to the path ... is denied` | The app's user cannot read the file | `chown 1654:1654` and `chmod 400` on the host file |
| `could not be read`, with `Could not find file` or `Could not find a part of the path` | Wrong path, or the file is not mounted | Compare the path in `NO_CREDENTIAL_KEY_FILE` with the mount |
| `which is empty` | The file was not fully written | Write it again from your saved copy |

If the app starts but saved credentials no longer work, it is reading a different key. Put the original back and restart. Do not re-enter credentials first: they would be saved under the wrong key.

## Going back to the default

Copy the key to `data/.credential_key`, remove `NO_CREDENTIAL_KEY_FILE` and the secret or volume from your Compose file, then run `docker compose up -d`. If you skip the copy, the app creates a new key, and your saved credentials become unreadable.
