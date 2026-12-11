package mam.proxy;

import java.lang.instrument.ClassFileTransformer;
import java.lang.instrument.Instrumentation;
import java.lang.reflect.Method;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.security.ProtectionDomain;
import java.util.Base64;
import java.util.Properties;
import java.util.Set;
import java.util.concurrent.Executor;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.jar.JarFile;
import java.util.regex.Pattern;
import mam.agent.WindowTitle;
import org.objectweb.asm.ClassReader;
import org.objectweb.asm.ClassVisitor;
import org.objectweb.asm.ClassWriter;
import org.objectweb.asm.MethodVisitor;
import org.objectweb.asm.Opcodes;

/** Configures the multiplayer proxy for supported Minecraft Java clients. */
public final class ClientProxyAgent {
    private record ClientMapping(String game, String initializer, String instance, String screen,
                                 String level, String connection, String title, Set<String> menus) { }
    private static final ClientMapping STOCK = new ClientMapping("gfj", "wu$1", "V", "x", "r", "R", "bn",
        Set.of("gsd", "gvp", "gri"));
    private static final ClientMapping FABRIC = new ClientMapping("net.minecraft.class_310", "net.minecraft.class_2535$1",
        "method_1551", "field_1755", "field_1687", "method_1562", "method_24287",
        Set.of("net.minecraft.class_442", "net.minecraft.class_500", "net.minecraft.class_420"));
    private static final ClientMapping NAMED = new ClientMapping("net.minecraft.client.Minecraft",
        "net.minecraft.network.Connection$1", "getInstance", "screen", "level", "getConnection", "createTitle",
        Set.of("net.minecraft.client.gui.screens.TitleScreen",
               "net.minecraft.client.gui.screens.multiplayer.JoinMultiplayerScreen",
               "net.minecraft.client.gui.screens.DirectJoinServerScreen"));
    private static final Set<String> FIELD_SCREEN_VERSIONS = Set.of("26.1", "26.1.1", "26.1.2");
    private static final Set<String> GUI_SCREEN_VERSIONS = Set.of("26.2", "26.3");
    private static final String HOOK = "mam.proxyhook.ChannelProxyHook";
    private static final Pattern VERSION_ID = Pattern.compile("\"id\"\\s*:\\s*\"([^\"]+)\"");
    private static Method setRoute;

    private record Route(InetSocketAddress address, String username, String password) { }

    public static synchronized void agentmain(String path, Instrumentation inst) {
        boolean ok = false;
        String message;
        try {
            Properties request = new Properties();
            try (var stream = Files.newInputStream(Path.of(path))) { request.load(stream); }
            long expires = Long.parseLong(request.getProperty("expires"));
            String action = request.getProperty("action");
            boolean inspect = "inspect".equals(action);
            if (!"set".equals(action) && !"clear".equals(action) && !inspect)
                throw new ProxyError("Yêu cầu cấu hình proxy không hợp lệ.");
            Route next = "set".equals(action) ? readRoute(request) : null;
            if (System.currentTimeMillis() >= expires) throw new ProxyError("Yêu cầu gắn proxy đã hết thời gian.");

            Class<?> gameClass = null;
            ClientMapping mapping = null;
            for (Class<?> type : inst.getAllLoadedClasses()) {
                var loader = type.getClassLoader();
                boolean system = loader == ClassLoader.getSystemClassLoader();
                boolean fabric = isFabric(loader);
                if (system && type.getName().equals(STOCK.game())) mapping = STOCK;
                else if (fabric && type.getName().equals(FABRIC.game())) mapping = FABRIC;
                else if ((system || fabric) && type.getName().equals(NAMED.game())) mapping = NAMED;
                else continue;
                gameClass = type;
                break;
            }
            String version = gameClass == null ? null : gameVersion(gameClass);
            if (version == null || (mapping == NAMED
                    ? !FIELD_SCREEN_VERSIONS.contains(version) && !GUI_SCREEN_VERSIONS.contains(version)
                    : !version.equals("1.21.11")))
                throw new ProxyError("Proxy hỗ trợ Minecraft Java 1.21.11, 26.1–26.1.2, 26.2 và 26.3, bản gốc hoặc Fabric.");
            Object client = gameClass.getMethod(mapping.instance()).invoke(null);
            if (!(client instanceof Executor executor)) throw new ProxyError("Minecraft chưa sẵn sàng.");
            var screen = screenReader(gameClass, mapping, version);
            var level = gameClass.getField(mapping.level());
            var getConnection = gameClass.getMethod(mapping.connection());
            var menus = mapping.menus();
            String titleMethod = mapping.title();

            if (inspect) prepareHook(gameClass.getClassLoader());
            else if (next != null && setRoute == null) install(inst, gameClass.getClassLoader(), mapping, version);
            var task = new FutureTask<Void>(() -> {
                if (System.currentTimeMillis() >= expires) throw new ProxyError("Yêu cầu gắn proxy đã hết thời gian.");
                Object currentScreen = screen.read(client);
                if (level.get(client) != null || getConnection.invoke(client) != null ||
                    currentScreen == null || !menus.contains(currentScreen.getClass().getName()))
                    throw new ProxyError("Hãy thoát server hoặc thế giới và quay lại menu Minecraft trước.");
                if (!inspect && setRoute != null) {
                    setRoute.invoke(null, next == null ? null : next.address(),
                        next == null ? null : next.username(), next == null ? null : next.password());
                    WindowTitle.setProxy(executor, titleMethod, next == null ? null : next.address());
                }
                return null;
            });
            executor.execute(task);
            try { task.get(4, TimeUnit.SECONDS); }
            finally { task.cancel(false); }
            ok = true;
            message = inspect ? "Client ở menu và tương thích SOCKS5. Cấu hình hiện tại được giữ nguyên."
                : next == null ? "Đã gỡ proxy. Kết nối mới sẽ dùng đường mạng trực tiếp."
                : "Đã gắn SOCKS5 cho kết nối server tiếp theo của client này.";
        } catch (ProxyError e) {
            message = e.getMessage();
        } catch (java.util.concurrent.ExecutionException e) {
            message = e.getCause() instanceof ProxyError error ? error.getMessage() : "Không kiểm tra được màn hình chờ của Minecraft.";
        } catch (java.util.concurrent.TimeoutException e) {
            message = "Minecraft chưa phản hồi. Hãy quay lại menu rồi thử lại.";
        } catch (Exception | LinkageError e) {
            message = "Không áp dụng được cấu hình proxy trên client này (" + e.getClass().getSimpleName() + ").";
        }
        try { Files.writeString(Path.of(path + ".result"), "ok=" + ok + "\n" + message + "\n"); }
        catch (java.io.IOException ignored) { }
    }

    @FunctionalInterface
    private interface ScreenReader {
        Object read(Object client) throws ReflectiveOperationException;
    }

    private static ScreenReader screenReader(Class<?> game, ClientMapping mapping, String version) throws ReflectiveOperationException {
        if (mapping != NAMED) return game.getField(mapping.screen())::get;
        var pendingConnection = game.getDeclaredField("pendingConnection");
        pendingConnection.setAccessible(true);
        if (GUI_SCREEN_VERSIONS.contains(version)) {
            var gui = game.getField("gui");
            var screen = gui.getType().getMethod(mapping.screen());
            var overlay = gui.getType().getMethod("overlay");
            return client -> {
                Object gameGui = gui.get(client);
                if (overlay.invoke(gameGui) != null || pendingConnection.get(client) != null) return null;
                return screen.invoke(gameGui);
            };
        }
        var screen = game.getField(mapping.screen());
        return client -> pendingConnection.get(client) == null ? screen.get(client) : null;
    }

    private static boolean isFabric(ClassLoader loader) {
        return loader != null && loader.getClass().getName().equals("net.fabricmc.loader.impl.launch.knot.KnotClassLoader");
    }

    private static String gameVersion(Class<?> game) throws Exception {
        var source = game.getProtectionDomain().getCodeSource();
        if (source == null) return null;
        try (var jar = new JarFile(Path.of(source.getLocation().toURI()).toFile())) {
            var manifest = jar.getJarEntry("version.json");
            if (manifest == null) return null;
            try (var stream = jar.getInputStream(manifest)) {
                var version = VERSION_ID.matcher(new String(stream.readNBytes(16384), StandardCharsets.UTF_8));
                return version.find() ? version.group(1) : null;
            }
        }
    }

    private static Route readRoute(Properties request) throws ProxyError {
        String host = decode(request, "host");
        int port = Integer.parseInt(request.getProperty("port"));
        if (host.isBlank() || port < 1 || port > 65535) throw new ProxyError("Địa chỉ SOCKS5 không hợp lệ.");
        String username = decode(request, "user");
        String password = decode(request, "password");
        if (username.isEmpty() && !password.isEmpty()) throw new ProxyError("Proxy có mật khẩu cần có tên đăng nhập.");
        if (username.length() > 255 || password.length() > 255 ||
            !StandardCharsets.US_ASCII.newEncoder().canEncode(username + password))
            throw new ProxyError("Thông tin đăng nhập SOCKS5 phải dùng ASCII và tối đa 255 ký tự mỗi trường.");
        InetSocketAddress address = new InetSocketAddress(host, port);
        if (address.isUnresolved()) throw new ProxyError("Không phân giải được địa chỉ SOCKS5.");
        return new Route(address, username, password);
    }

    private static String decode(Properties request, String key) {
        return new String(Base64.getDecoder().decode(request.getProperty(key, "")), StandardCharsets.UTF_8);
    }

    private static void install(Instrumentation inst, ClassLoader loader, ClientMapping mapping, String version) throws Exception {
        Class<?> target = Class.forName(mapping.initializer(), false, loader);
        if (!target.getSuperclass().getName().equals("io.netty.channel.ChannelInitializer") ||
            !inst.isRetransformClassesSupported() || !inst.isModifiableClass(target))
            throw new ProxyError("Client này không hỗ trợ gắn SOCKS5.");
        Method routeSetter = prepareHook(loader);
        var transformer = new ClientChannelTransformer(target);
        inst.addTransformer(transformer, true);
        try {
            inst.retransformClasses(target);
            if (!transformer.applied)
                throw new ProxyError("Không tìm thấy bước khởi tạo kết nối server của Minecraft " + version + ".");
            setRoute = routeSetter;
        } finally {
            if (setRoute == null) inst.removeTransformer(transformer);
        }
    }

    private static Method prepareHook(ClassLoader loader) throws Exception {
        if (isFabric(loader)) {
            var base = Class.forName("net.fabricmc.loader.impl.launch.FabricLauncherBase", true, loader);
            var launcherType = Class.forName("net.fabricmc.loader.impl.launch.FabricLauncher", true, loader);
            var launcher = base.getMethod("getLauncher").invoke(null);
            Path agentJar = Path.of(ClientProxyAgent.class.getProtectionDomain().getCodeSource().getLocation().toURI());
            launcherType.getMethod("addToClassPath", Path.class, String[].class).invoke(launcher, agentJar,
                new String[] { "mam.proxyhook.", "io.netty.handler.proxy.", "io.netty.handler.codec.socksx." });
        }
        Class<?> hook = Class.forName(HOOK, true, loader);
        var prepare = hook.getMethod("prepare");
        var channelType = Class.forName("io.netty.channel.Channel", false, loader);
        if (prepare.invoke(null) != channelType) throw new ProxyError("Không ghép được SOCKS5 với Netty của client.");
        return hook.getMethod("setRoute", InetSocketAddress.class, String.class, String.class);
    }

    static final class ClientChannelTransformer implements ClassFileTransformer {
        private final Class<?> target;
        volatile boolean applied;

        ClientChannelTransformer(Class<?> target) { this.target = target; }

        @Override public byte[] transform(Module module, ClassLoader loader, String name, Class<?> type,
                                          ProtectionDomain domain, byte[] bytes) {
            if (target != type) return null;
            var reader = new ClassReader(bytes);
            var writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
            boolean[] found = { false };
            reader.accept(new ClassVisitor(Opcodes.ASM9, writer) {
                @Override public MethodVisitor visitMethod(int access, String name, String descriptor, String signature, String[] exceptions) {
                    var method = super.visitMethod(access, name, descriptor, signature, exceptions);
                    if (!name.equals("initChannel") || !descriptor.equals("(Lio/netty/channel/Channel;)V")) return method;
                    found[0] = true;
                    return new MethodVisitor(Opcodes.ASM9, method) {
                        @Override public void visitCode() {
                            super.visitCode();
                            super.visitVarInsn(Opcodes.ALOAD, 1);
                            super.visitMethodInsn(Opcodes.INVOKESTATIC, HOOK.replace('.', '/'),
                                "configureChannel", "(Ljava/lang/Object;)V", false);
                        }
                    };
                }
            }, 0);
            if (!found[0]) return null;
            applied = true;
            return writer.toByteArray();
        }
    }

    private static final class ProxyError extends Exception {
        ProxyError(String message) { super(message); }
    }

    private ClientProxyAgent() { }
}
