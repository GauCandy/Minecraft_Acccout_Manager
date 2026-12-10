package mam.agent;

import com.sun.tools.attach.VirtualMachine;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;

/**
 * Attaches to a running Minecraft process and loads {@link SessionAgent} into it.
 *
 * <p>Usage: {@code java -cp mc-session-agent.jar mam.agent.SessionInjector <pid> <request-file>}.
 * The request file is written by the desktop app and also receives the result; the token is
 * never passed on the command line. Exit code 0 means the in-game session was swapped.
 */
public final class SessionInjector {
    public static void main(String[] args) {
        if (args.length != 2) {
            System.err.println("usage: SessionInjector <pid> <request-file>");
            System.exit(2);
            return;
        }
        String pid = args[0].trim();
        Path request = Paths.get(args[1]);
        Path result = Paths.get(args[1] + ".result");

        // Start clean so a stale result from an earlier run can never be mistaken for this one.
        try { Files.deleteIfExists(result); } catch (IOException ignored) { }

        // The jar holding this class is the same jar the target must load as its agent.
        String agentJar;
        try {
            agentJar = Paths.get(SessionInjector.class.getProtectionDomain().getCodeSource().getLocation().toURI()).toString();
        } catch (Exception e) {
            fail(result, "Không xác định được đường dẫn agent jar: " + e.getMessage());
            return;
        }
        if (!agentJar.toLowerCase().endsWith(".jar")) {
            fail(result, "Agent phải chạy từ file .jar, không phải thư mục class rời.");
            return;
        }

        VirtualMachine vm = null;
        try {
            vm = VirtualMachine.attach(pid);
            // The agent reads the request file (and writes <request>.result) itself.
            vm.loadAgent(agentJar, request.toAbsolutePath().toString());
        } catch (Throwable t) {
            // loadAgent rethrows AgentInitializationException when agentmain exits non-zero; the
            // agent still wrote its own result in that case, so prefer that over this message.
            if (!Files.exists(result)) {
                fail(result, "Không gắn được vào tiến trình game (" + pid + "): " + t.getClass().getSimpleName() + ": " + t.getMessage());
                return;
            }
        } finally {
            if (vm != null) { try { vm.detach(); } catch (IOException ignored) { } }
        }

        boolean ok = readOk(result);
        System.out.print(readAll(result));
        System.exit(ok ? 0 : 1);
    }

    private static boolean readOk(Path result) {
        try {
            for (String line : Files.readAllLines(result)) {
                if (line.startsWith("ok=")) return line.substring(3).trim().equalsIgnoreCase("true");
            }
        } catch (IOException ignored) { }
        return false;
    }

    private static String readAll(Path result) {
        try { return Files.readString(result); } catch (IOException e) { return ""; }
    }

    private static void fail(Path result, String message) {
        try { Files.writeString(result, "ok=false\n" + message + "\n"); } catch (IOException ignored) { }
        System.out.print("ok=false\n" + message + "\n");
        System.exit(1);
    }

    private SessionInjector() { }
}
