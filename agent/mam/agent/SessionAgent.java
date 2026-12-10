package mam.agent;

import java.io.IOException;
import java.lang.instrument.Instrumentation;
import java.lang.reflect.Field;
import java.lang.reflect.Modifier;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Deque;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.regex.Pattern;

/**
 * Runs inside the live game. Finds the session object by the shape of its fields — never by
 * class or field names, which Mojang obfuscates and which change every version — and rewrites
 * the player name, UUID and access token so the next server login uses the chosen account.
 */
public final class SessionAgent {
    private static final Pattern NAME = Pattern.compile("^\\w{2,16}$");
    private static final Pattern UUID_ANY = Pattern.compile("^[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}$");
    private static final int MAX_NODES = 400_000;
    private static final int MAX_DEPTH = 40;

    public static void agentmain(String requestFile, Instrumentation inst) {
        Path request = Paths.get(requestFile);
        Path result = Paths.get(requestFile + ".result");
        StringBuilder log = new StringBuilder();
        boolean ok = false;
        try {
            Map<String, String> req = readRequest(request);
            String name = req.getOrDefault("name", "").trim();
            String uuid = req.getOrDefault("uuid", "").trim();
            String token = req.getOrDefault("token", "").trim();
            if (name.isEmpty() || uuid.isEmpty() || token.isEmpty())
                throw new IllegalArgumentException("Thiếu name, uuid hoặc token trong yêu cầu.");

            ok = swap(inst, name, uuid, token, log);
            if (ok) {
                String title = req.getOrDefault("title", "").trim();
                String icon = req.getOrDefault("icon", "").trim();
                // Read the icon now: the app deletes its temp file as soon as this call returns.
                List<int[]> sizes = new ArrayList<>();
                List<byte[]> pixels = new ArrayList<>();
                if (!icon.isEmpty()) readIcon(Paths.get(icon), sizes, pixels, log);
                WindowDecor.apply(lastClient, title.isEmpty() ? null : title, sizes, pixels, log);
            }
        } catch (Throwable t) {
            log.append("Lỗi: ").append(t).append('\n');
        } finally {
            write(result, ok, log.toString());
        }
    }

    // A game may be started with -javaagent for a preloaded agent; same entry point, no request yet.
    public static void agentmain(String requestFile) { }

    private static boolean swap(Instrumentation inst, String name, String uuid, String token, StringBuilder log) {
        Object session = findSession(inst, log);
        if (session == null) {
            log.append("Không tìm thấy phiên đăng nhập trong game. ")
               .append("Hãy chắc chắn bạn đang ở màn hình chính của Minecraft (đã vào game), rồi thử lại.\n");
            return false;
        }
        log.append("Đã tìm thấy phiên: ").append(session.getClass().getName()).append('\n');

        Old old = readOld(session);
        // Since 1.20.2 the session keeps a java.util.UUID; older versions keep it as a String.
        Object uuidToWrite;
        if (old.uuidField != null && old.uuidField.getType() == UUID.class) {
            uuidToWrite = parseUuid(uuid);
            if (uuidToWrite == null) { log.append("UUID của tài khoản không hợp lệ: ").append(uuid).append('\n'); return false; }
        } else {
            uuidToWrite = old.uuidDashed ? dash(uuid) : undash(uuid);
        }

        boolean nameSet = setField(session, old.nameField, name, "tên", log);
        boolean uuidSet = setField(session, old.uuidField, uuidToWrite, "uuid", log);
        boolean tokenSet = setField(session, old.tokenField, token, "token", log);

        // GameProfiles cache name+id for skins and the server handshake; refresh any that still
        // carry the old identity so the display name and skin follow the swap too.
        // Cosmetic follow-up: the session is already swapped, so nothing here may fail the swap.
        try {
            int profiles = updateProfiles(inst, old, name, uuid, log);
            if (profiles > 0) log.append("Đã cập nhật ").append(profiles).append(" GameProfile.\n");
        } catch (Throwable t) {
            log.append("Bỏ qua cập nhật GameProfile: ").append(t.getClass().getSimpleName()).append('\n');
        }

        if (tokenSet && uuidSet) {
            log.append("Thành công. Lần vào server tiếp theo sẽ dùng tài khoản ").append(name).append(".\n");
            if (!nameSet) log.append("Lưu ý: chưa đổi được tên hiển thị, nhưng token và UUID đã đổi nên vẫn đăng nhập đúng tài khoản.\n");
            return true;
        }
        log.append("Chưa đổi được token hoặc UUID của phiên. Phiên bản game này có thể lưu phiên theo cách khác.\n");
        return false;
    }

    /** The name, uuid and token fields on the session object, plus the old identity for matching profiles. */
    private static final class Old {
        Field nameField, uuidField, tokenField;
        String name, uuid;
        boolean uuidDashed;
    }

    private static Old readOld(Object session) {
        Old old = new Old();
        Field uuidF = null, nameF = null;
        String uuidVal = null, nameVal = null;
        List<Field> others = new ArrayList<>();
        for (Field f : declaredFieldsSafe(session.getClass())) {
            if (Modifier.isStatic(f.getModifiers())) continue;
            if (f.getType() == UUID.class) {
                Object v = get(f, session);
                if (v != null && uuidF == null) { uuidF = f; uuidVal = v.toString(); }
                continue;
            }
            if (f.getType() != String.class) continue;
            String v = (String) get(f, session);
            // An empty or missing token (offline / "cracked" sessions, e.g. from Meteor) is still the token slot.
            if (v != null && UUID_ANY.matcher(v).matches()) { if (uuidF == null) { uuidF = f; uuidVal = v; } continue; }
            if (v != null && NAME.matcher(v).matches() && nameF == null) { nameF = f; nameVal = v; continue; }
            others.add(f);
        }
        // The access token is the longest remaining string (a JWT never matches the name pattern).
        Field token = null;
        int longestLen = -2;
        for (Field f : others) {
            String v = (String) get(f, session);
            int len = v == null ? -1 : v.length();
            if (len > longestLen) { longestLen = len; token = f; }
        }
        old.tokenField = token;
        old.uuidField = uuidF;
        old.nameField = nameF;
        old.uuid = uuidVal;
        old.name = nameVal;
        old.uuidDashed = uuidVal != null && uuidVal.indexOf('-') >= 0;
        return old;
    }

    // --- Finding the session object -------------------------------------------------------------

    /**
     * BFS from the largest self-singleton (the Minecraft client is a huge class that keeps a static
     * reference to itself) looking for an object shaped like the session: three-plus String fields,
     * one a UUID and one a long token. Falls back to all static roots if no such singleton is found.
     */
    /** The game client object found by the last search; it runs tasks on the render thread. */
    private static Object lastClient;

    private static Object findSession(Instrumentation inst, StringBuilder log) {
        List<Object> roots = new ArrayList<>();
        Object singleton = largestSelfSingleton(inst);
        lastClient = singleton;
        if (singleton != null) {
            log.append("Điểm bắt đầu: ").append(singleton.getClass().getName()).append('\n');
            roots.add(singleton);
        }
        if (roots.isEmpty()) {
            log.append("Không thấy đối tượng game chính; quét toàn bộ.\n");
            for (Class<?> c : inst.getAllLoadedClasses()) collectStatics(c, roots);
        }
        return bfsForSession(roots);
    }

    /**
     * The game client: a big class holding a static reference to itself. Mods (Meteor, Sodium, …)
     * often have big self-singletons too, so a singleton that is also an {@link java.util.concurrent.Executor}
     * wins: the Minecraft client is the executor of the render thread, mod singletons are not.
     */
    private static Object largestSelfSingleton(Instrumentation inst) {
        Object best = null, bestExecutor = null;
        int bestFields = 20, bestExecutorFields = 20; // ignore small self-referential types
        for (Class<?> c : inst.getAllLoadedClasses()) {
            if (c.isArray() || c.isInterface() || c.isPrimitive()) continue;
            String n = c.getName();
            if (n.startsWith("java.") || n.startsWith("jdk.") || n.startsWith("sun.") || n.startsWith("mam.agent.")) continue;
            for (Field f : declaredFieldsSafe(c)) {
                if (!Modifier.isStatic(f.getModifiers()) || f.getType() != c) continue;
                Object value = get(f, null);
                if (value == null) continue;
                int count = instanceFieldCount(c);
                if (value instanceof java.util.concurrent.Executor) {
                    if (count > bestExecutorFields) { bestExecutorFields = count; bestExecutor = value; }
                } else if (count > bestFields) { bestFields = count; best = value; }
            }
        }
        return bestExecutor != null ? bestExecutor : best;
    }

    private static Object bfsForSession(List<Object> roots) {
        Map<Object, Boolean> seen = new IdentityHashMap<>();
        Deque<Node> queue = new ArrayDeque<>();
        for (Object r : roots) if (r != null && seen.put(r, Boolean.TRUE) == null) queue.add(new Node(r, 0));
        int nodes = 0;
        Object weak = null;
        while (!queue.isEmpty() && nodes < MAX_NODES) {
            Node node = queue.poll();
            nodes++;
            Object o = node.value;
            Class<?> cls = o.getClass();
            int match = sessionMatch(o, cls);
            if (match == 2) return o;
            if (match == 1 && weak == null) weak = o;
            if (node.depth >= MAX_DEPTH) continue;
            enqueueChildren(o, cls, node.depth, seen, queue);
        }
        // No object carried a full-length token (offline or placeholder session): use the closest
        // object that still has a name, an id and a token slot.
        return weak;
    }

    private static void enqueueChildren(Object o, Class<?> cls, int depth, Map<Object, Boolean> seen, Deque<Node> queue) {
        if (o instanceof Object[]) {
            for (Object e : (Object[]) o) push(e, depth, seen, queue);
            return;
        }
        if (cls.isArray()) return; // primitive array: no references
        // Mods replace some game collections with ones that throw on purpose when read (FerriteCore's
        // block-state neighbour table, for one). Skip whatever won't iterate; its fields are still walked.
        try {
            if (o instanceof Collection) { for (Object e : (Collection<?>) o) push(e, depth, seen, queue); }
            if (o instanceof Map) { for (Map.Entry<?, ?> e : ((Map<?, ?>) o).entrySet()) { push(e.getKey(), depth, seen, queue); push(e.getValue(), depth, seen, queue); } }
        } catch (Throwable ignored) { }
        for (Class<?> k = cls; k != null && k != Object.class; k = k.getSuperclass()) {
            // Don't walk into the JDK's own internals; the session lives in game/authlib classes.
            String pkg = k.getName();
            if (pkg.startsWith("java.") || pkg.startsWith("jdk.") || pkg.startsWith("sun.")) continue;
            for (Field f : declaredFieldsSafe(k)) {
                if (Modifier.isStatic(f.getModifiers()) || f.getType().isPrimitive() || f.getType() == String.class) continue;
                push(get(f, o), depth + 1, seen, queue);
            }
        }
    }

    private static void push(Object e, int depth, Map<Object, Boolean> seen, Deque<Node> queue) {
        if (e == null) return;
        Class<?> c = e.getClass();
        if (c.isPrimitive()) return;
        if (c.isArray() && c.getComponentType().isPrimitive()) return;
        if (seen.put(e, Boolean.TRUE) != null) return;
        queue.add(new Node(e, depth));
    }

    /**
     * 2 = session with a real access token, 1 = session shape but short token, 0 = not a session.
     * Old versions keep the uuid as a String; 1.20.2+ keep a java.util.UUID next to only two Strings
     * (name and token), so the id may come from either kind of field.
     */
    private static int sessionMatch(Object o, Class<?> cls) {
        if (cls.isArray() || o instanceof Collection || o instanceof Map) return 0;
        String pkg = cls.getName();
        if (pkg.startsWith("java.") || pkg.startsWith("jdk.") || pkg.startsWith("sun.") || pkg.startsWith("javax.")) return 0;
        boolean hasUuid = false, hasName = false;
        int tokenLen = -1;
        for (Field f : declaredFieldsSafe(cls)) {
            if (Modifier.isStatic(f.getModifiers())) continue;
            if (f.getType() == UUID.class) { if (get(f, o) != null) hasUuid = true; continue; }
            if (f.getType() != String.class) continue;
            String v = (String) get(f, o);
            if (v == null) { tokenLen = Math.max(tokenLen, 0); continue; } // empty token slot
            if (UUID_ANY.matcher(v).matches()) hasUuid = true;
            else if (!hasName && NAME.matcher(v).matches()) hasName = true;
            else tokenLen = Math.max(tokenLen, v.length());
        }
        if (!hasUuid || !hasName || tokenLen < 0) return 0;
        return tokenLen >= 40 ? 2 : 1; // Minecraft access tokens are long JWTs
    }

    private static final class Node {
        final Object value; final int depth;
        Node(Object value, int depth) { this.value = value; this.depth = depth; }
    }

    // --- GameProfile (stable authlib class name) ------------------------------------------------

    private static int updateProfiles(Instrumentation inst, Old old, String name, String uuid, StringBuilder log) {
        Class<?> profileClass = null;
        for (Class<?> c : inst.getAllLoadedClasses()) {
            if (c.getName().equals("com.mojang.authlib.GameProfile")) { profileClass = c; break; }
        }
        if (profileClass == null) return 0;
        Field idField = fieldOfType(profileClass, UUID.class);
        Field nameField = fieldOfType(profileClass, String.class);
        if (idField == null) return 0;

        List<Object> roots = new ArrayList<>();
        Object singleton = lastClient; // already found by findSession; skip a second class scan
        if (singleton != null) roots.add(singleton);
        else for (Class<?> c : inst.getAllLoadedClasses()) collectStatics(c, roots);

        UUID newId = parseUuid(uuid);
        UUID oldId = old.uuid != null ? parseUuid(old.uuid) : null;

        int updated = 0;
        Map<Object, Boolean> seen = new IdentityHashMap<>();
        Deque<Node> queue = new ArrayDeque<>();
        for (Object r : roots) if (r != null && seen.put(r, Boolean.TRUE) == null) queue.add(new Node(r, 0));
        int nodes = 0;
        while (!queue.isEmpty() && nodes < MAX_NODES) {
            Node node = queue.poll();
            nodes++;
            Object o = node.value;
            if (profileClass.isInstance(o)) {
                UUID id = (UUID) get(idField, o);
                boolean match = (oldId != null && oldId.equals(id)) || (old.name != null && old.name.equals(get(nameField, o)));
                if (match && newId != null) {
                    if (setFinal(idField, o, newId)) updated++;
                    if (nameField != null) setFinal(nameField, o, name);
                }
            }
            if (node.depth < MAX_DEPTH) enqueueChildren(o, o.getClass(), node.depth, seen, queue);
        }
        return updated;
    }

    // --- small reflective helpers ---------------------------------------------------------------

    private static boolean setField(Object target, Field f, Object value, String what, StringBuilder log) {
        if (f == null) { log.append("Không tìm thấy trường ").append(what).append(".\n"); return false; }
        if (setFinal(f, target, value)) { log.append("Đã đổi ").append(what).append(".\n"); return true; }
        log.append("Không ghi được trường ").append(what).append(".\n");
        return false;
    }

    private static boolean setFinal(Field f, Object target, Object value) {
        try { f.setAccessible(true); f.set(target, value); return true; }
        catch (Throwable t) { return false; }
    }

    private static Object get(Field f, Object target) {
        try { f.setAccessible(true); return f.get(target); } catch (Throwable t) { return null; }
    }

    private static void collectStatics(Class<?> c, List<Object> out) {
        if (c.isArray() || c.isPrimitive()) return;
        for (Field f : declaredFieldsSafe(c)) {
            if (!Modifier.isStatic(f.getModifiers()) || f.getType().isPrimitive() || f.getType() == String.class) continue;
            Object v = get(f, null);
            if (v != null) out.add(v);
        }
    }

    private static Field[] declaredFieldsSafe(Class<?> c) {
        try { return c.getDeclaredFields(); } catch (Throwable t) { return new Field[0]; }
    }

    private static int instanceFieldCount(Class<?> c) {
        int n = 0;
        for (Class<?> k = c; k != null && k != Object.class; k = k.getSuperclass())
            for (Field f : declaredFieldsSafe(k)) if (!Modifier.isStatic(f.getModifiers())) n++;
        return n;
    }

    private static Field fieldOfType(Class<?> c, Class<?> type) {
        for (Field f : declaredFieldsSafe(c)) if (f.getType() == type && !Modifier.isStatic(f.getModifiers())) return f;
        return null;
    }

    private static String undash(String uuid) { return uuid.replace("-", ""); }

    private static String dash(String uuid) {
        String u = undash(uuid);
        if (u.length() != 32) return uuid;
        return u.substring(0, 8) + "-" + u.substring(8, 12) + "-" + u.substring(12, 16) + "-" + u.substring(16, 20) + "-" + u.substring(20);
    }

    private static UUID parseUuid(String uuid) {
        try { return UUID.fromString(dash(uuid)); } catch (Throwable t) { return null; }
    }

    /** Icon file from the app: repeated [int width][int height][width*height RGBA bytes], big-endian. */
    private static void readIcon(Path path, List<int[]> sizes, List<byte[]> pixels, StringBuilder log) {
        try (java.io.DataInputStream in = new java.io.DataInputStream(new java.io.BufferedInputStream(Files.newInputStream(path)))) {
            while (in.available() > 0) {
                int w = in.readInt(), h = in.readInt();
                if (w <= 0 || h <= 0 || w > 512 || h > 512) break;
                byte[] rgba = new byte[w * h * 4];
                in.readFully(rgba);
                sizes.add(new int[] { w, h });
                pixels.add(rgba);
            }
        } catch (Throwable t) {
            log.append("Không đọc được ảnh icon: ").append(t.getMessage()).append('\n');
        }
    }

    private static Map<String, String> readRequest(Path path) throws IOException {
        Map<String, String> map = new java.util.HashMap<>();
        for (String line : Files.readAllLines(path, StandardCharsets.UTF_8)) {
            int eq = line.indexOf('=');
            if (eq > 0) map.put(line.substring(0, eq).trim(), line.substring(eq + 1));
        }
        return map;
    }

    private static void write(Path result, boolean ok, String log) {
        try { Files.writeString(result, "ok=" + ok + "\n" + log, StandardCharsets.UTF_8); } catch (IOException ignored) { }
    }

    private SessionAgent() { }
}
