# In-game session agent

A tiny Java agent that swaps the logged-in Minecraft account **inside a running
game**, so a server login on the main menu uses the account you pick in the app —
no mod loader, no game restart.

- `SessionInjector` attaches to the game process (HotSpot Attach API) and loads
  the agent into it.
- `SessionAgent` runs inside the game. It finds the live session object by the
  *shape* of its fields (not by names, which Mojang obfuscates and which differ
  per version) and replaces the player name, UUID and access token.

The injector and agent live in one jar: `mc-session-agent.jar`.

## Build

Needs a JDK (not just a JRE — the Attach API lives in the `jdk.attach` module).

```
javac -d out --release 17 mam/agent/*.java
jar --create --file mc-session-agent.jar --manifest MANIFEST.MF -C out .
```

`packaging/build-agent.(ps1|sh)` does this and drops the jar into the app.

## Protocol

The app writes a request file (`name`, `uuid`, `token`, one `key=value` per line,
UTF-8) and runs:

```
java -cp mc-session-agent.jar mam.agent.SessionInjector <pid> <request-file>
```

The token never appears on the command line. The injector loads the agent with
the request-file path as its only argument; the agent writes a sibling
`<request-file>.result` file (`ok=true|false`, then a human log) and the injector
prints it. Exit code 0 only when the swap succeeded.
