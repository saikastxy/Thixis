#!/bin/sh
cd -P "$(dirname "$0")" || exit 1
machine=$(/usr/bin/uname -m)
case "$machine" in
    arm64)
        ./LanTerminal-arm64 "$@"
        status=$?
        ;;
    x86_64)
        if [ "$(/usr/sbin/sysctl -in sysctl.proc_translated 2>/dev/null)" = "1" ]; then
            /usr/bin/arch -arm64 ./LanTerminal-arm64 "$@"
        else
            ./LanTerminal-amd64 "$@"
        fi
        status=$?
        ;;
    *)
        printf '不支持的 Mac 处理器：%s\n' "$machine" >&2
        status=1
        ;;
esac
if [ "$status" -ne 0 ] && [ -t 0 ]; then
    printf '\n按 Enter 关闭窗口。\n'
    IFS= read -r reply
fi
exit "$status"
