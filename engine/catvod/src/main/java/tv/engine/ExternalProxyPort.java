package tv.engine;

import java.io.InputStream;
import java.lang.reflect.Modifier;
import java.net.URL;
import java.net.URLClassLoader;
import java.net.URI;
import java.util.ArrayList;
import java.util.*;
import org.objectweb.asm.ClassReader;
import org.objectweb.asm.ClassVisitor;
import org.objectweb.asm.MethodVisitor;
import org.objectweb.asm.Opcodes;
import org.objectweb.asm.tree.*;
import org.objectweb.asm.tree.analysis.*;

/** Binds the SDK proxy port without guessing names of obfuscated static fields. */
public final class ExternalProxyPort {
    private ExternalProxyPort() { }

    public static boolean bind(Class<?> proxy, int port) throws Exception {
        if (port <= 0 || port > 65535) throw new IllegalArgumentException("Invalid proxy port");
        String owner = proxy.getName().replace('.', '/');
        String resource = owner + ".class";
        URL url = proxy.getClassLoader() instanceof URLClassLoader loader
                ? loader.findResource(resource) : proxy.getResource("/" + resource);
        if (url == null) return false;
        var instructions = new ArrayList<String>();
        try (InputStream stream = url.openStream()) {
            var reader = new ClassReader(stream);
            if (!reader.getClassName().equals(owner)) return false;
            reader.accept(new ClassVisitor(Opcodes.ASM9) {
                @Override public MethodVisitor visitMethod(int access, String name, String descriptor,
                        String signature, String[] exceptions) {
                    if (!name.equals("getPort") || !descriptor.equals("()I") || (access & Opcodes.ACC_STATIC) == 0) return null;
                    return new MethodVisitor(Opcodes.ASM9) {
                        @Override public void visitFieldInsn(int op, String declaring, String field, String desc) {
                            instructions.add(op == Opcodes.GETSTATIC && declaring.equals(owner) && desc.equals("I") ? "field:" + field : "invalid");
                        }
                        @Override public void visitMethodInsn(int op, String declaring, String method, String desc, boolean iface) {
                            instructions.add(op == Opcodes.INVOKESTATIC && declaring.equals(owner) && desc.equals("()V") ? "init" : "invalid");
                        }
                        @Override public void visitInsn(int op) { instructions.add(op == Opcodes.IRETURN ? "return" : "invalid"); }
                        @Override public void visitIntInsn(int op, int value) { instructions.add("invalid"); }
                        @Override public void visitVarInsn(int op, int index) { instructions.add("invalid"); }
                        @Override public void visitTypeInsn(int op, String type) { instructions.add("invalid"); }
                        @Override public void visitJumpInsn(int op, org.objectweb.asm.Label label) { instructions.add("invalid"); }
                        @Override public void visitLdcInsn(Object value) { instructions.add("invalid"); }
                        @Override public void visitIincInsn(int index, int value) { instructions.add("invalid"); }
                        @Override public void visitInvokeDynamicInsn(String name, String desc, org.objectweb.asm.Handle bootstrap, Object... args) { instructions.add("invalid"); }
                        @Override public void visitTableSwitchInsn(int min, int max, org.objectweb.asm.Label label, org.objectweb.asm.Label... labels) { instructions.add("invalid"); }
                        @Override public void visitLookupSwitchInsn(org.objectweb.asm.Label label, int[] keys, org.objectweb.asm.Label[] labels) { instructions.add("invalid"); }
                        @Override public void visitMultiANewArrayInsn(String desc, int dimensions) { instructions.add("invalid"); }
                        @Override public void visitTryCatchBlock(org.objectweb.asm.Label start, org.objectweb.asm.Label end, org.objectweb.asm.Label handler, String type) { instructions.add("invalid"); }
                    };
                }
            }, ClassReader.SKIP_DEBUG | ClassReader.SKIP_FRAMES);
        }
        if (instructions.size() == 3 && instructions.get(0).equals("init")) instructions.remove(0);
        boolean direct=instructions.size()==2&&instructions.get(0).startsWith("field:")&&instructions.get(1).equals("return");
        String fieldName=direct?instructions.get(0).substring(6):urlPortField(url,owner);
        if(fieldName==null)return false;
        var field = proxy.getDeclaredField(fieldName);
        if (field.getType() != int.class || !Modifier.isStatic(field.getModifiers()) || Modifier.isFinal(field.getModifiers())) return false;
        field.setAccessible(true);
        if(!direct) {
            // URL-only SDK variants have no getPort(). Verify the data flow first, then
            // require their actual endpoint to use this listener before accepting a binding.
            var endpoint=proxy.getDeclaredMethod("getUrl");
            if(endpoint.getReturnType()!=String.class||!Modifier.isStatic(endpoint.getModifiers()))return false;
            endpoint.setAccessible(true);int previous=field.getInt(null);boolean accepted=false;
            try {
                field.setInt(null,port);Object result=endpoint.invoke(null);
                if(result instanceof String text) {
                    URI uri=URI.create(text);
                    accepted="http".equals(uri.getScheme())&&"127.0.0.1".equals(uri.getHost())&&uri.getPort()==port&&
                            ("/proxy".equals(uri.getPath())||"/proxy/".equals(uri.getPath()))&&
                            uri.getRawQuery()==null&&uri.getRawFragment()==null&&uri.getRawUserInfo()==null;
                }
                return accepted;
            } catch(ReflectiveOperationException|IllegalArgumentException error){return false;}
            finally{if(!accepted)field.setInt(null,previous);}
        }
        field.setInt(null,port);
        return true;
    }

    private static String urlPortField(URL resource,String owner)throws Exception {
        var type=new ClassNode();
        try(var stream=resource.openStream()){new ClassReader(stream).accept(type,ClassReader.SKIP_DEBUG|ClassReader.SKIP_FRAMES);}
        if(!owner.equals(type.name))return null;
        MethodNode getter=null;boolean handler=false;
        for(var method:type.methods) {
            if(method.name.equals("getPort")&&method.desc.equals("()I"))return null; // Never weaken a rejected explicit getter.
            if(method.name.equals("getUrl")&&method.desc.equals("()Ljava/lang/String;")&&(method.access&Opcodes.ACC_STATIC)!=0)getter=method;
            if(method.name.equals("proxy")&&method.desc.equals("(Ljava/util/Map;)[Ljava/lang/Object;")&&(method.access&Opcodes.ACC_STATIC)!=0)handler=true;
        }
        if(getter==null||!handler||getter.instructions.size()>4096)return null;
        var fields=new HashSet<String>();MethodInsnNode append=null;
        var positions=new IdentityHashMap<AbstractInsnNode,Integer>();int index=0;
        for(var instruction:getter.instructions) {
            positions.put(instruction,index++);
            if(instruction instanceof FieldInsnNode field&&field.getOpcode()==Opcodes.GETSTATIC&&field.owner.equals(owner)&&field.desc.equals("I"))fields.add(field.name);
            if(instruction instanceof MethodInsnNode call&&call.owner.equals("java/lang/StringBuilder")&&call.name.equals("append")&&call.desc.equals("(I)Ljava/lang/StringBuilder;")) {
                if(append!=null)return null;append=call;
            }
        }
        if(fields.size()!=1||append==null)return null;
        Frame<SourceValue>[] frames;
        try{frames=new Analyzer<>(new SourceInterpreter()).analyze(owner,getter);}catch(AnalyzerException malformed){return null;}
        var frame=frames[positions.get(append)];if(frame==null||frame.getStackSize()<2)return null;
        var origins=new HashSet<String>();
        if(!collectOrigins(frame.getStack(frame.getStackSize()-1),frames,positions,Collections.newSetFromMap(new IdentityHashMap<>()),owner,origins))return null;
        return origins.equals(fields)?fields.iterator().next():null;
    }

    private static boolean collectOrigins(SourceValue value,Frame<SourceValue>[] frames,
            IdentityHashMap<AbstractInsnNode,Integer> positions,Set<AbstractInsnNode> visited,String owner,Set<String> fields) {
        if(value==null||value.insns.isEmpty())return false;
        for(var instruction:value.insns) {
            if(!visited.add(instruction))continue;
            if(instruction instanceof FieldInsnNode field&&field.getOpcode()==Opcodes.GETSTATIC&&field.owner.equals(owner)&&field.desc.equals("I"))fields.add(field.name);
            else if(instruction.getOpcode()==Opcodes.ICONST_0){} // DEX register initialization before its field assignment.
            else if(instruction instanceof VarInsnNode variable) {
                var frame=frames[positions.get(variable)];if(frame==null)return false;
                SourceValue input;
                if(variable.getOpcode()==Opcodes.ILOAD)input=frame.getLocal(variable.var);
                else if(variable.getOpcode()==Opcodes.ISTORE&&frame.getStackSize()>0)input=frame.getStack(frame.getStackSize()-1);
                else return false;
                if(!collectOrigins(input,frames,positions,visited,owner,fields))return false;
            } else return false; // Arithmetic, counters and method-produced values cannot authorize field mutation.
        }
        return true;
    }
}
