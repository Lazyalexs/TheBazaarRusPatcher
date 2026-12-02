#!/bin/bash
cd "$(dirname "$0")" || exit 1
./TheBazaarRusPatcher
status=$?
printf '\nНажмите Enter, чтобы закрыть окно...'
read -r _
exit "$status"
