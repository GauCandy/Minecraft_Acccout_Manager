#!/bin/sh
# Compiles the in-game session agent into agent/mc-session-agent.jar. Needs a JDK (javac + jar).
set -e
agent_dir="$(cd "$(dirname "$0")/../agent" && pwd)"

javac_bin="javac"
jar_bin="jar"
if [ -n "$JAVA_HOME" ] && [ -x "$JAVA_HOME/bin/javac" ]; then
    javac_bin="$JAVA_HOME/bin/javac"
    jar_bin="$JAVA_HOME/bin/jar"
fi

cd "$agent_dir"
rm -rf out
"$javac_bin" -d out --release 17 mam/agent/*.java
"$jar_bin" --create --file mc-session-agent.jar --manifest MANIFEST.MF -C out .
rm -rf out
echo "Đã build agent: $agent_dir/mc-session-agent.jar"
python3 "$agent_dir/../packaging/build-proxy-agent.py" "$(dirname "$(command -v "$javac_bin")")"
