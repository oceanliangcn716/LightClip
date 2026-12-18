#!/bin/zsh
set -euo pipefail
cd "${0:A:h}/.."
go_tool="${1:-go}"
printf 'The Go programming language and standard library\n\n'
cat "$("$go_tool" env GOROOT)/LICENSE"
"$go_tool" -C core list -deps -f '{{with .Module}}{{if not .Main}}{{.Path}}|{{.Dir}}{{end}}{{end}}' . |
  sed '/^$/d' | sort -u | while IFS='|' read -r module directory; do
    if [[ -f "$directory/LICENSE" ]]; then
      printf '\n%s\n\n' "$module"
      cat "$directory/LICENSE"
    fi
  done
