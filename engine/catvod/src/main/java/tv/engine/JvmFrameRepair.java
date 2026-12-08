package tv.engine;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.util.*;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;
import org.objectweb.asm.ClassReader;
import org.objectweb.asm.ClassVisitor;
import org.objectweb.asm.ClassWriter;
import org.objectweb.asm.MethodVisitor;
import org.objectweb.asm.Opcodes;

/** Rebuilds JVM verification frames using class metadata, without loading source classes. */
final class JvmFrameRepair {
    private static final String OBJECT = "java/lang/Object";
    private record TypeInfo(String parent, List<String> interfaces, boolean isInterface) { }
    private final Map<String, TypeInfo> types = new HashMap<>();

    private void index(byte[] bytes) {
        var reader = new ClassReader(bytes);
        types.put(reader.getClassName(), new TypeInfo(reader.getSuperName(), List.of(reader.getInterfaces()), (reader.getAccess() & Opcodes.ACC_INTERFACE) != 0));
    }

    private TypeInfo type(String name) {
        TypeInfo known = types.get(name);
        if (known != null) return known;
        try (InputStream input = JvmFrameRepair.class.getClassLoader().getResourceAsStream(name + ".class")) {
            if (input != null) { index(input.readNBytes(8 * 1024 * 1024)); return types.get(name); }
        } catch (IOException ignored) { }
        var unknown = new TypeInfo(name.equals(OBJECT) ? null : OBJECT, List.of(), false);
        types.put(name, unknown);
        return unknown;
    }

    private static boolean array(String name) { return name.startsWith("["); }
    private static String component(String array) {
        String value = array.substring(1);
        return value.startsWith("L") ? value.substring(1, value.length() - 1) : value;
    }
    private static boolean primitive(String name) { return name.length() == 1 && "ZBCSIJFD".contains(name); }

    private boolean assignable(String target, String value) {
        if (target.equals(value) || target.equals(OBJECT)) return true;
        if (array(value)) {
            if (target.equals("java/lang/Cloneable") || target.equals("java/io/Serializable")) return true;
            if (!array(target)) return false;
            String a = component(target), b = component(value);
            return primitive(a) || primitive(b) ? a.equals(b) : assignable(a, b);
        }
        if (array(target)) return false;
        var pending = new ArrayDeque<String>();
        var seen = new HashSet<String>();
        pending.add(value);
        while (!pending.isEmpty() && seen.size() < 4096) {
            String current = pending.removeFirst();
            if (!seen.add(current)) continue;
            if (current.equals(target)) return true;
            TypeInfo info = type(current);
            if (info.parent != null) pending.add(info.parent);
            pending.addAll(info.interfaces);
        }
        return false;
    }

    private String common(String first, String second) {
        if (assignable(first, second)) return first;
        if (assignable(second, first)) return second;
        if (array(first) && array(second)) {
            String a = component(first), b = component(second);
            if (primitive(a) || primitive(b)) return OBJECT;
            String parent = common(a, b);
            return "[" + (array(parent) ? parent : "L" + parent + ";");
        }
        if (array(first) || array(second) || type(first).isInterface || type(second).isInterface) return OBJECT;
        var seen = new HashSet<String>();
        for (String parent = type(first).parent; parent != null && seen.add(parent); parent = type(parent).parent)
            if (assignable(parent, second)) return parent;
        return OBJECT;
    }

    private byte[] frames(byte[] bytes) {
        var reader = new ClassReader(bytes);
        var privateMethods = new HashSet<String>();
        var needsV18 = new boolean[]{false};
        var isIface = (reader.getAccess() & Opcodes.ACC_INTERFACE) != 0;
        reader.accept(new ClassVisitor(Opcodes.ASM9) {
            @Override
            public MethodVisitor visitMethod(int access, String name, String descriptor, String signature, String[] exceptions) {
                if ((access & Opcodes.ACC_PRIVATE) != 0) privateMethods.add(name + descriptor);
                if (isIface && !"<clinit>".equals(name) && (access & Opcodes.ACC_ABSTRACT) == 0) needsV18[0] = true;
                return new MethodVisitor(Opcodes.ASM9) {
                    @Override
                    public void visitMethodInsn(int opcode, String owner, String mName, String mDesc, boolean isInterface) {
                        if ((opcode == Opcodes.INVOKESTATIC || opcode == Opcodes.INVOKESPECIAL) &&
                                !isInterface && owner != null && !array(owner) && type(owner).isInterface) {
                            needsV18[0] = true;
                        }
                    }
                };
            }
        }, ClassReader.SKIP_DEBUG | ClassReader.SKIP_FRAMES);

        var writer = new ClassWriter(ClassWriter.COMPUTE_FRAMES | ClassWriter.COMPUTE_MAXS) {
            @Override protected String getCommonSuperClass(String first, String second) { return common(first, second); }
        };
        var className = reader.getClassName();
        var superName = reader.getSuperName();
        var repair = new ClassVisitor(Opcodes.ASM9, writer) {
            @Override
            public void visit(int version, int access, String name, String signature, String sup, String[] interfaces) {
                int major = version & 0xFFFF;
                int effective = needsV18[0] && major < Opcodes.V1_8 ? Opcodes.V1_8 : version;
                super.visit(effective, access, name, signature, sup, interfaces);
            }

            @Override
            public MethodVisitor visitMethod(int access, String name, String descriptor, String signature, String[] exceptions) {
                var next = super.visitMethod(access, name, descriptor, signature, exceptions);
                return new MethodVisitor(Opcodes.ASM9, next) {
                    @Override
                    public void visitMethodInsn(int opcode, String owner, String mName, String mDesc, boolean isInterface) {
                        String targetOwner = owner;
                        boolean targetInterface = isInterface;
                        // DEX invoke-super may name the subclass itself; JVM invokespecial requires the superclass to avoid self-recursion.
                        if (opcode == Opcodes.INVOKESPECIAL && superName != null && !isIface &&
                                className.equals(targetOwner) && !"<init>".equals(mName) &&
                                !privateMethods.contains(mName + mDesc)) {
                            targetOwner = superName;
                        }
                        // DEX invoke-static/invoke-super does not tag interface owners; JVM 8+ requires InterfaceMethodref.
                        if ((opcode == Opcodes.INVOKESTATIC || opcode == Opcodes.INVOKESPECIAL) &&
                                !targetInterface && targetOwner != null && !array(targetOwner) &&
                                type(targetOwner).isInterface) {
                            targetInterface = true;
                        }
                        super.visitMethodInsn(opcode, targetOwner, mName, mDesc, targetInterface);
                    }
                };
            }
        };
        reader.accept(repair, ClassReader.SKIP_FRAMES);
        return writer.toByteArray();
    }

    static void repair(File source) throws IOException {
        var metadata = new JvmFrameRepair();
        var temporary = Files.createTempFile(source.toPath().getParent(), "frames-", ".jar");
        try {
            try (var input = new ZipFile(source)) {
                for (var entry : Collections.list(input.entries())) if (entry.getName().endsWith(".class")) {
                    if (entry.getSize() < 0 || entry.getSize() > 8 * 1024 * 1024) throw new IOException("Converted class exceeds limit");
                    try (var stream = input.getInputStream(entry)) { metadata.index(stream.readAllBytes()); }
                }
                try (var output = new ZipOutputStream(Files.newOutputStream(temporary))) {
                    for (var entry : Collections.list(input.entries())) {
                        if (entry.isDirectory()) continue;
                        output.putNextEntry(new ZipEntry(entry.getName()));
                        try (var stream = input.getInputStream(entry)) {
                            if (entry.getName().endsWith(".class")) output.write(metadata.frames(stream.readAllBytes()));
                            else stream.transferTo(output);
                        }
                        output.closeEntry();
                    }
                }
            }
            Files.move(temporary, source.toPath(), StandardCopyOption.REPLACE_EXISTING);
        } catch (RuntimeException failure) {
            throw new IOException("Converted class verification frames could not be rebuilt", failure);
        } finally { Files.deleteIfExists(temporary); }
    }
}
