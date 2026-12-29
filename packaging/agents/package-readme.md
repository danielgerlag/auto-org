# $displayName

$longDescription

## Use it

Ask in your own words, for example:

$prompts

New organizations start as drafts: every tool is mocked until you approve going live. Your AI app can propose
changes and list approvals, but only you can answer them.

## What it runs and sends

The package contains a small launcher, not the server itself. On first start the launcher uses an installed
`$executable` that is compatible with version $version, or downloads that version from
$downloadUrl and refuses to run it unless its SHA-256 matches the
one built into this package. Later starts use the copy already on your computer.

The first download is about 80 MB. If your AI app stops waiting before it finishes, start the server again; the
download continues where it left off. To avoid the wait, install `$executable` first: $installUrl

The server runs on your computer. It contacts a model provider or another service only when an organization you
run is configured to use one.

Documentation: $documentation

Help: $support
