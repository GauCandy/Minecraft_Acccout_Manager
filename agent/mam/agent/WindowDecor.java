package mam.agent;

import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.util.List;
import java.util.concurrent.Executor;

/**
 * Renames the game window and replaces its icon through the game's own LWJGL/GLFW, reached by
 * reflection so the agent needs no LWJGL at compile time. GLFW window calls must run on the
 * render thread, so every call is posted to the game client, which is an {@link Executor} for it.
 * The game rewrites its title when screens change, so a background thread re-applies ours.
 */
final class WindowDecor {
    private static volatile String title;
    private static volatile Executor renderThread;
    private static Thread keeper;

    static void apply(Object client, String newTitle, List<int[]> sizes, List<byte[]> pixels, StringBuilder log) {
        if (!(client instanceof Executor)) {
            log.append("Không đổi được tên/icon cửa sổ: không tìm thấy luồng vẽ của game.\n");
            return;
        }
        Executor executor = (Executor) client;
        ClassLoader loader = client.getClass().getClassLoader();
        final Class<?> glfw;
        try { glfw = Class.forName("org.lwjgl.glfw.GLFW", true, loader); }
        catch (Throwable t) { log.append("Không đổi được tên/icon cửa sổ: không thấy LWJGL.\n"); return; }

        renderThread = executor;
        if (newTitle != null) {
            title = newTitle;
            executor.execute(() -> setTitle(glfw, newTitle));
            startKeeper(glfw);
            log.append("Đã đổi tên cửa sổ.\n");
        }
        if (!sizes.isEmpty()) {
            executor.execute(() -> setIcon(glfw, loader, sizes, pixels));
            log.append("Đã đổi icon cửa sổ.\n");
        }
    }

    private static synchronized void startKeeper(Class<?> glfw) {
        if (keeper != null && keeper.isAlive()) return;
        keeper = new Thread(() -> {
            while (true) {
                try { Thread.sleep(1000); } catch (InterruptedException e) { return; }
                String t = title;
                Executor ex = renderThread;
                if (t == null || ex == null) continue;
                try { ex.execute(() -> setTitle(glfw, t)); } catch (Throwable ignored) { }
            }
        }, "mam-window-title");
        keeper.setDaemon(true);
        keeper.start();
    }

    private static long window(Class<?> glfw) throws Exception {
        return (long) glfw.getMethod("glfwGetCurrentContext").invoke(null);
    }

    private static void setTitle(Class<?> glfw, String t) {
        try {
            long win = window(glfw);
            if (win == 0) return;
            // Skip when unchanged (GLFW 3.4+ can read the title back) to avoid needless repaints.
            try {
                Object current = glfw.getMethod("glfwGetWindowTitle", long.class).invoke(null, win);
                if (t.equals(current)) return;
            } catch (NoSuchMethodException ignored) { }
            glfw.getMethod("glfwSetWindowTitle", long.class, CharSequence.class).invoke(null, win, t);
        } catch (Throwable ignored) { }
    }

    private static void setIcon(Class<?> glfw, ClassLoader loader, List<int[]> sizes, List<byte[]> pixels) {
        Object images = null;
        try {
            long win = window(glfw);
            if (win == 0) return;
            Class<?> imageClass = Class.forName("org.lwjgl.glfw.GLFWImage", true, loader);
            images = imageClass.getMethod("malloc", int.class).invoke(null, sizes.size());
            Method get = images.getClass().getMethod("get", int.class);
            Method set = imageClass.getMethod("set", int.class, int.class, ByteBuffer.class);
            ByteBuffer[] keepAlive = new ByteBuffer[sizes.size()];
            for (int i = 0; i < sizes.size(); i++) {
                byte[] rgba = pixels.get(i);
                ByteBuffer buf = ByteBuffer.allocateDirect(rgba.length);
                buf.put(rgba).flip();
                keepAlive[i] = buf;
                set.invoke(get.invoke(images, i), sizes.get(i)[0], sizes.get(i)[1], buf);
            }
            for (Method m : glfw.getMethods()) {
                if (m.getName().equals("glfwSetWindowIcon") && m.getParameterCount() == 2
                        && m.getParameterTypes()[1].isInstance(images)) {
                    m.invoke(null, win, images);
                    break;
                }
            }
            java.lang.ref.Reference.reachabilityFence(keepAlive);
        } catch (Throwable ignored) {
        } finally {
            if (images != null) {
                try { images.getClass().getMethod("free").invoke(images); } catch (Throwable ignored) { }
            }
        }
    }

    private WindowDecor() { }
}
