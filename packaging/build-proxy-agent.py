"""Build the standalone Minecraft network agent with pinned Java libraries."""

import hashlib
import pathlib
import subprocess
import sys
import tempfile
import urllib.request
import zipfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
AGENT = ROOT / "agent"
MAVEN = "https://repo.maven.apache.org/maven2/"
DEPENDENCIES = (
    ("org/ow2/asm/asm/9.8/asm-9.8.jar",
     "876eab6a83daecad5ca67eb9fcabb063c97b5aeb8cf1fca7a989ecde17522051", "org/objectweb/asm/"),
    ("io/netty/netty-handler-proxy/4.2.7.Final/netty-handler-proxy-4.2.7.Final.jar",
     "8a31f546099256a5b9365213a1a950cc7fd2ceb9827ac63e0506216df6fa72f6", "io/netty/handler/proxy/"),
    ("io/netty/netty-codec-socks/4.2.7.Final/netty-codec-socks-4.2.7.Final.jar",
     "a5e245fb9038544d2a9bc8db86efd819aa6adb3be3257a879dafbe1bf78eff33", "io/netty/handler/codec/socksx/"),
)
MANIFEST = """Manifest-Version: 1.0
Main-Class: mam.agent.SessionInjector
Agent-Class: mam.proxy.ClientProxyAgent
Can-Retransform-Classes: true

"""


def main():
    cache = ROOT / ".checks" / "proxy-java-deps"
    cache.mkdir(parents=True, exist_ok=True)
    javac = str(pathlib.Path(sys.argv[1]) / "javac") if len(sys.argv) > 1 else "javac"
    dependencies = []
    for coordinate, digest, prefix in DEPENDENCIES:
        jar = cache / coordinate.rsplit("/", 1)[1]
        content = jar.read_bytes() if jar.exists() else b""
        if hashlib.sha256(content).hexdigest() != digest:
            with urllib.request.urlopen(MAVEN + coordinate, timeout=25) as response:
                content = response.read()
            if hashlib.sha256(content).hexdigest() != digest:
                raise RuntimeError(f"Dependency checksum did not match: {jar.name}")
            jar.write_bytes(content)
        dependencies.append((jar, prefix))

    with tempfile.TemporaryDirectory(dir=cache) as work:
        stage = pathlib.Path(work)
        subprocess.run([javac, "--release", "17", "-d", str(stage), "-cp", str(dependencies[0][0]),
                        str(AGENT / "mam" / "agent" / "SessionInjector.java"),
                        str(AGENT / "mam" / "agent" / "WindowTitle.java"),
                        str(AGENT / "proxy" / "mam" / "proxy" / "ClientProxyAgent.java"),
                        str(AGENT / "proxy" / "mam" / "proxyhook" / "ChannelProxyHook.java")], check=True)
        output = stage / "mc-proxy-agent.jar"
        with zipfile.ZipFile(output, "w", zipfile.ZIP_DEFLATED) as bundled:
            bundled.writestr("META-INF/MANIFEST.MF", MANIFEST)
            for compiled in sorted(stage.rglob("*.class")):
                bundled.write(compiled, compiled.relative_to(stage).as_posix())
            for jar, prefix in dependencies:
                with zipfile.ZipFile(jar) as dependency:
                    for name in dependency.namelist():
                        if name.startswith(prefix) and name.endswith(".class"):
                            bundled.writestr(name, dependency.read(name))
                        elif pathlib.PurePosixPath(name).name.upper().startswith(("LICENSE", "NOTICE")) and not name.endswith("/"):
                            bundled.writestr(f"META-INF/licenses/{jar.stem}/{pathlib.PurePosixPath(name).name}", dependency.read(name))
        output.replace(AGENT / output.name)
    print("Built mc-proxy-agent.jar")


if __name__ == "__main__":
    main()
