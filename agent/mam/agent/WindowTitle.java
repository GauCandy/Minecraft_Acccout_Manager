package mam.agent;

import java.lang.reflect.Method;
import java.net.InetSocketAddress;
import java.util.concurrent.Executor;

/** Keeps the account and proxy agents from overwriting each other's window title. */
public final class WindowTitle {
    private static volatile String accountTitle;
    private static volatile String proxyLabel;
    private static Object client;
    private static Method nativeTitle;
    private static boolean keeperStarted;

    static void setAccount(Executor renderThread, Class<?> glfw, String title) {
        accountTitle = title;
        refresh(glfw);
        startKeeper(renderThread, glfw);
    }

    public static void setProxy(Executor renderThread, String titleMethod, InetSocketAddress address) {
        try {
            Class<?> game = renderThread.getClass();
            Class<?> glfw = Class.forName("org.lwjgl.glfw.GLFW", true, game.getClassLoader());
            if (nativeTitle == null) {
                Method method = game.getDeclaredMethod(titleMethod);
                method.setAccessible(true);
                client = renderThread;
                nativeTitle = method;
            }
            proxyLabel = address == null ? null : formatProxy(address);
            refresh(glfw);
            if (address != null) startKeeper(renderThread, glfw);
        } catch (ReflectiveOperationException | RuntimeException | LinkageError ignored) {
            // The window label is cosmetic. The network route has already been applied.
        }
    }

    private static String formatProxy(InetSocketAddress address) {
        String host = address.getHostString();
        if (host.indexOf(':') >= 0 && !host.startsWith("[")) host = "[" + host + "]";
        return " | Proxy: " + host + ":" + address.getPort();
    }

    private static void startKeeper(Executor renderThread, Class<?> glfw) {
        if (keeperStarted) return;
        Thread keeper = new Thread(() -> {
            while (true) {
                try { Thread.sleep(1000); } catch (InterruptedException e) { return; }
                if (accountTitle == null && proxyLabel == null) continue;
                try {
                    renderThread.execute(() -> {
                        if (accountTitle != null || proxyLabel != null) refresh(glfw);
                    });
                } catch (RuntimeException ignored) { }
            }
        }, "mam-window-title");
        keeper.setDaemon(true);
        keeper.start();
        keeperStarted = true;
    }

    private static void refresh(Class<?> glfw) {
        try {
            long window = (long) glfw.getMethod("glfwGetCurrentContext").invoke(null);
            if (window == 0) return;
            String title = accountTitle;
            if (title == null) title = (String) nativeTitle.invoke(client);
            if (proxyLabel != null) title += proxyLabel;
            try {
                Object current = glfw.getMethod("glfwGetWindowTitle", long.class).invoke(null, window);
                if (title.equals(current)) return;
            } catch (NoSuchMethodException ignored) { }
            glfw.getMethod("glfwSetWindowTitle", long.class, CharSequence.class).invoke(null, window, title);
        } catch (ReflectiveOperationException | RuntimeException | LinkageError ignored) { }
    }

    private WindowTitle() { }
}
