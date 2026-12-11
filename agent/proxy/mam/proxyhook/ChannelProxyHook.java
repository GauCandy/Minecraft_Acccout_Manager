package mam.proxyhook;

import java.lang.reflect.Constructor;
import java.lang.reflect.Method;
import java.net.InetSocketAddress;
import java.net.SocketAddress;

/** Loaded alongside the game's Netty classes, including in Fabric's class loader. */
public final class ChannelProxyHook {
    private record Route(InetSocketAddress address, String username, String password) { }
    private record ChannelAccess(Class<?> channelType, Method pipeline, Method addFirst, Constructor<?> anonymous,
                                 Constructor<?> authenticated, Method setTimeout) { }
    private static volatile Route route;
    private static ChannelAccess channels;

    public static Class<?> prepare() throws ReflectiveOperationException {
        ClassLoader loader = ChannelProxyHook.class.getClassLoader();
        Class<?> channel = Class.forName("io.netty.channel.Channel", false, loader);
        Class<?> pipeline = Class.forName("io.netty.channel.ChannelPipeline", false, loader);
        Class<?> handler = Class.forName("io.netty.channel.ChannelHandler", false, loader);
        Class<?> socks = Class.forName("io.netty.handler.proxy.Socks5ProxyHandler", true, loader);
        // Verify that the proxy handler uses the same Netty classes as the game's channels.
        if (!handler.isAssignableFrom(socks)) throw new LinkageError("Incompatible Netty class loaders");
        channels = new ChannelAccess(channel, channel.getMethod("pipeline"), pipeline.getMethod("addFirst", String.class, handler),
            socks.getConstructor(SocketAddress.class), socks.getConstructor(SocketAddress.class, String.class, String.class),
            socks.getMethod("setConnectTimeoutMillis", long.class));
        return channels.channelType();
    }

    public static void setRoute(InetSocketAddress address, String username, String password) {
        route = address == null ? null : new Route(address, username, password);
    }

    // Called only by the multiplayer socket initializer, before the socket connects.
    public static void configureChannel(Object channel) {
        Route chosen = route;
        if (chosen == null) return;
        try {
            var access = channels;
            Object handler = chosen.username().isEmpty() ? access.anonymous().newInstance(chosen.address())
                : access.authenticated().newInstance(chosen.address(), chosen.username(), chosen.password());
            access.setTimeout().invoke(handler, 10_000L);
            access.addFirst().invoke(access.pipeline().invoke(channel), "mam-game-socks5", handler);
        } catch (ReflectiveOperationException e) {
            // Netty closes the channel if initialization fails. Never fall back to connecting directly.
            throw new IllegalStateException("Không khởi tạo được SOCKS5 cho kết nối Minecraft.");
        }
    }

    private ChannelProxyHook() { }
}
