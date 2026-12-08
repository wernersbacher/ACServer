#!/bin/sh
# Seeds the AssettoServer build of this image into the volume at $TARGET (default /target):
#   1. copies /opt/assettoserver to $TARGET/.<version>.tmp-<pid> and renames it to $TARGET/<version>
#      (skipped when that version is already there),
#   2. points the symlink $TARGET/current at <version> atomically (new link under a temporary name, then mv -T),
#   3. keeps the 2 most recently seeded versions and removes older ones (never the one current points to).
# Runs as any uid that owns $TARGET, with a read-only root file system and without network.
set -eu
umask 022

SOURCE=${SOURCE:-/opt/assettoserver}
TARGET=${TARGET:-/target}
KEEP=2

version=$(cat "$SOURCE/VERSION")
case "$version" in
    v[0-9]*) ;;
    *) echo "seed: invalid version '$version' in $SOURCE/VERSION" >&2; exit 1 ;;
esac
case "$version" in
    */*|*..*) echo "seed: invalid version '$version' in $SOURCE/VERSION" >&2; exit 1 ;;
esac

if [ ! -d "$TARGET" ] || [ ! -w "$TARGET" ]; then
    echo "seed: $TARGET is not a writable directory (uid $(id -u))" >&2
    exit 1
fi

# Leftovers of an interrupted run.
for stale in "$TARGET"/.v*.tmp-* "$TARGET"/.current.tmp-*; do
    [ -e "$stale" ] || [ -L "$stale" ] || continue
    rm -rf "$stale"
done

if [ -f "$TARGET/$version/VERSION" ] && [ "$(cat "$TARGET/$version/VERSION")" = "$version" ]; then
    echo "seed: $version already present"
else
    tmp="$TARGET/.$version.tmp-$$"
    rm -rf "$TARGET/$version"
    cp -R "$SOURCE" "$tmp"
    chmod -R a+rX,go-w "$tmp"
    chmod 0755 "$tmp/AssettoServer"
    mv "$tmp" "$TARGET/$version"
    echo "seed: copied $version"
fi
# The modification time marks the order in which versions were seeded (used for pruning).
touch "$TARGET/$version"

link="$TARGET/.current.tmp-$$"
ln -s "$version" "$link"
mv -T "$link" "$TARGET/current"
echo "seed: current -> $(readlink "$TARGET/current")"

current=$(readlink "$TARGET/current")
n=0
for dir in $(cd "$TARGET" && ls -1dt v[0-9]* 2>/dev/null); do
    [ -d "$TARGET/$dir" ] && [ ! -L "$TARGET/$dir" ] || continue
    n=$((n + 1))
    if [ "$n" -gt "$KEEP" ] && [ "$dir" != "$current" ]; then
        rm -rf "$TARGET/$dir"
        echo "seed: removed $dir"
    fi
done
