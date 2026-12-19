#!/usr/bin/env bash
set -euo pipefail

export PATH="$HOME/.dotnet:/usr/share/dotnet:$PATH"
ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SKILL_SRC="$ROOT_DIR/skill/tsuyu"
PUBLISH_DIR="$ROOT_DIR/dist/cli"

mkdir -p "$HOME/.local/bin" "$HOME/.agents/skills" "$HOME/.claude/skills"

dotnet publish "$ROOT_DIR/src/Tsuyu/Tsuyu.csproj" -c Release -o "$PUBLISH_DIR" --nologo

cat > "$HOME/.local/bin/tsuyu" <<EOF
#!/usr/bin/env bash
export PATH="\$HOME/.dotnet:/usr/share/dotnet:\$PATH"
exec "$PUBLISH_DIR/tsuyu" "\$@"
EOF
chmod +x "$HOME/.local/bin/tsuyu"

ln -sfn "$SKILL_SRC" "$HOME/.agents/skills/tsuyu"
ln -sfn "$SKILL_SRC" "$HOME/.claude/skills/tsuyu"

echo "OK  binario: $PUBLISH_DIR/tsuyu"
echo "OK  cli:     $HOME/.local/bin/tsuyu"
echo "OK  skill:   $HOME/.agents/skills/tsuyu"
echo "OK  skill:   $HOME/.claude/skills/tsuyu"
