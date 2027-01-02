# Provision server plugins from a lockfile

Use a lockfile to deploy the same external plugins on every replica. Each entry pins
a package ID, version, ZIP SHA-256 and source. Keep the server build fixed separately
because it supplies the bundled plugins. Only an explicit restore downloads files.
Starting a server never runs a restore.

## Create an offline lockfile

Start with trusted ZIPs. Check release hashes against a trusted channel or use
artifacts from your own build. The lock command records the bytes you give it.
It cannot establish who published them.

```bash
cd release
aorg-server plugin lock --lock plugins.lock.json ./*.zip
```

Include just the plugin ZIPs and all their external dependencies. Offline ZIPs
must sit beside the lockfile and have portable filenames. The command writes
entries in ID order and refuses to overwrite an existing lockfile. Review the
hashes and source names before committing the lockfile.

## Use an OCI registry

When the same ZIPs are published as OCI artifacts, generate a registry lock
from the local copies. The command does not contact the registry.

```bash
aorg-server plugin lock --lock registry.lock.json ./*.zip --registry registry.example.com/team/plugins
```

The file uses JSON schema version 1. The following example uses a placeholder
digest. Each entry specifies exactly one of `registry` or `archive`. Mixed
sources are supported. To use an offline ZIP, replace `registry` with
`"archive": "board-1.0.0.zip"`.

```json
{
  "schemaVersion": 1,
  "plugins": [
    {
      "id": "board",
      "version": "1.0.0",
      "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
      "registry": "registry.example.com/team/plugins"
    }
  ]
}
```

Restore uses the registry stored in each entry. It ignores
`AORG_PLUGIN_REGISTRY`. Install ORAS and configure registry credentials on
the provisioning machine. Keep credentials out of lockfiles.

## Restore to a new directory

```bash
aorg-server plugin restore --lock plugins.lock.json --plugin-dir /srv/aorg/plugins-v2
aorg-server plugin verify --all --plugin-dir /srv/aorg/plugins-v2
```

Choose a destination that does not exist. Restore checks package hashes, IDs,
versions, compatibility, export conflicts and dependencies in a sibling staging
directory. It publishes the entire set with a single rename after validation.
On failure it discards staged files and leaves existing installations alone.

Lock creation and restore inspect metadata without executing provider code.
`verify --all` runs registration with the server's permissions. Review the
lockfile and trust all plugins before verification. After verification, make
the directory read-only to the service, point `AORG_PLUGIN_DIR` at it and
restart. Keep the previous directory for rollback.
