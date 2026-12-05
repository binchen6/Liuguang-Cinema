package tv.engine;

import com.googlecode.d2j.*;
import com.googlecode.d2j.node.*;
import com.googlecode.d2j.reader.*;
import com.googlecode.d2j.visitors.*;
import com.googlecode.d2j.dex.Dex2jar;
import java.net.*;
import java.nio.file.*;
import java.util.*;

/** Executable DEX fixtures for optimized constructors and retained exception/finally semantics. */
public class JvmConversionRegression {
    private static final String OWNER = "Lfixture/Result;";
    private static int checks;
    private static void check(boolean value, String name) {
        if (!value) throw new AssertionError(name);
        checks++; System.out.println("PASS " + name);
    }
    private static final class NodeReader implements BaseDexFileReader {
        private final DexFileNode node;
        NodeReader(DexFileNode node) { this.node = node; }
        public int getDexVersion() { return DexConstants.DEX_035; }
        public List<String> getClassNames() { return node.clzs.stream().map(c -> c.className).toList(); }
        public void accept(DexFileVisitor visitor) { node.accept(visitor); }
        public void accept(DexFileVisitor visitor, int config) { node.accept(visitor); }
        public void accept(DexFileVisitor visitor, int first, int second) { node.accept(visitor); }
    }
    private static DexFileNode fixture() {
        var file = new DexFileNode(); file.visitDexFileVersion(DexConstants.DEX_035);
        var type = file.visit(DexConstants.ACC_PUBLIC, OWNER, "Ljava/lang/Object;", null);
        type.visitField(DexConstants.ACC_PUBLIC, new Field(OWNER, "value", "I"), null).visitEnd();
        var method = type.visitMethod(DexConstants.ACC_PUBLIC | DexConstants.ACC_CONSTRUCTOR,
                new Method(OWNER, "<init>", new String[0], "V"));
        var code = method.visitCode(); code.visitRegister(1);
        code.visitMethodStmt(Op.INVOKE_DIRECT, new int[]{0}, new Method("Ljava/lang/Object;", "<init>", new String[0], "V"));
        code.visitStmt0R(Op.RETURN_VOID); code.visitEnd(); method.visitEnd();

        method = type.visitMethod(DexConstants.ACC_PUBLIC | DexConstants.ACC_STATIC, new Method(OWNER, "create", new String[0], OWNER));
        code = method.visitCode(); code.visitRegister(2);
        code.visitTypeStmt(Op.NEW_INSTANCE, 0, 0, OWNER);
        // Valid optimized DEX: the empty constructor has been inlined to its super call.
        code.visitMethodStmt(Op.INVOKE_DIRECT, new int[]{0}, new Method("Ljava/lang/Object;", "<init>", new String[0], "V"));
        code.visitConstStmt(Op.CONST, 1, 42);
        code.visitFieldStmt(Op.IPUT, 1, 0, new Field(OWNER, "value", "I"));
        code.visitStmt1R(Op.RETURN_OBJECT, 0); code.visitEnd(); method.visitEnd();

        String removedBase = "Lfixture/RemovedBase;", removedLeaf = "Lfixture/RemovedLeaf;";
        file.visit(DexConstants.ACC_PUBLIC,removedBase,"Ljava/lang/RuntimeException;",null).visitEnd();
        file.visit(DexConstants.ACC_PUBLIC,removedLeaf,removedBase,null).visitEnd();
        method = type.visitMethod(DexConstants.ACC_PUBLIC | DexConstants.ACC_STATIC,
                new Method(OWNER,"createFailure",new String[]{"Ljava/lang/Throwable;"},removedLeaf));
        code=method.visitCode();code.visitRegister(4);
        code.visitTypeStmt(Op.NEW_INSTANCE,0,0,removedLeaf);
        code.visitConstStmt(Op.CONST,2,0);
        code.visitTypeStmt(Op.NEW_INSTANCE,1,0,"Ljava/lang/StringBuilder;");
        code.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{1},new Method("Ljava/lang/StringBuilder;","<init>",new String[0],"V"));
        code.visitStmt2R(Op.MOVE_OBJECT,2,0);
        code.visitConstStmt(Op.CONST,0,0); // The original register is reused; the object survives through its alias.
        code.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{2,3},new Method("Ljava/lang/RuntimeException;","<init>",new String[]{"Ljava/lang/Throwable;"},"V"));
        code.visitStmt1R(Op.RETURN_OBJECT,2);code.visitEnd();method.visitEnd();

        String wideBase="Lfixture/WideBase;",wideLeaf="Lfixture/WideLeaf;";
        var wideType=file.visit(DexConstants.ACC_PUBLIC,wideBase,"Ljava/lang/Object;",null);
        wideType.visitField(DexConstants.ACC_PUBLIC,new Field(wideBase,"value","J"),null).visitEnd();
        wideType.visitField(DexConstants.ACC_PUBLIC,new Field(wideBase,"fraction","D"),null).visitEnd();
        var wideConstructor=wideType.visitMethod(DexConstants.ACC_PUBLIC|DexConstants.ACC_CONSTRUCTOR,
                new Method(wideBase,"<init>",new String[]{"J","D"},"V"));
        var wideCode=wideConstructor.visitCode();wideCode.visitRegister(5);
        wideCode.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{0},new Method("Ljava/lang/Object;","<init>",new String[0],"V"));
        wideCode.visitFieldStmt(Op.IPUT_WIDE,1,0,new Field(wideBase,"value","J"));
        wideCode.visitFieldStmt(Op.IPUT_WIDE,3,0,new Field(wideBase,"fraction","D"));
        wideCode.visitStmt0R(Op.RETURN_VOID);wideCode.visitEnd();wideConstructor.visitEnd();wideType.visitEnd();
        file.visit(DexConstants.ACC_PUBLIC,wideLeaf,wideBase,null).visitEnd();
        method=type.visitMethod(DexConstants.ACC_PUBLIC|DexConstants.ACC_STATIC,new Method(OWNER,"createWide",new String[]{"J","D"},wideLeaf));
        code=method.visitCode();code.visitRegister(5);code.visitTypeStmt(Op.NEW_INSTANCE,0,0,wideLeaf);
        code.visitMethodStmt(Op.INVOKE_DIRECT_RANGE,new int[]{0,1,2,3,4},new Method(wideBase,"<init>",new String[]{"J","D"},"V"));
        code.visitStmt1R(Op.RETURN_OBJECT,0);code.visitEnd();method.visitEnd();

        String branchBase="Lfixture/BranchBase;",branchLeaf="Lfixture/BranchLeaf;";
        var branchType=file.visit(DexConstants.ACC_PUBLIC|DexConstants.ACC_ABSTRACT,branchBase,"Ljava/lang/Object;",null);
        branchType.visitField(DexConstants.ACC_PUBLIC,new Field(branchBase,"payload","Ljava/lang/Object;"),null).visitEnd();branchType.visitEnd();
        file.visit(DexConstants.ACC_PUBLIC,branchLeaf,branchBase,null).visitEnd();
        method=type.visitMethod(DexConstants.ACC_PUBLIC|DexConstants.ACC_STATIC,new Method(OWNER,"createBranched",new String[]{"Ljava/lang/String;"},branchLeaf));
        code=method.visitCode();code.visitRegister(3);code.visitTypeStmt(Op.NEW_INSTANCE,0,0,branchLeaf);
        var fallbackBranch=new DexLabel();var branchJoin=new DexLabel();
        code.visitJumpStmt(Op.IF_EQZ,2,-1,fallbackBranch);code.visitStmt2R(Op.MOVE_OBJECT,1,2);code.visitJumpStmt(Op.GOTO,-1,-1,branchJoin);
        code.visitLabel(fallbackBranch);code.visitConstStmt(Op.CONST_STRING,1,"fallback");code.visitLabel(branchJoin);
        code.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{0},new Method("Ljava/lang/Object;","<init>",new String[0],"V"));
        code.visitFieldStmt(Op.IPUT_OBJECT,1,0,new Field(branchBase,"payload","Ljava/lang/Object;"));
        code.visitStmt1R(Op.RETURN_OBJECT,0);code.visitEnd();method.visitEnd();

        method=type.visitMethod(DexConstants.ACC_PUBLIC|DexConstants.ACC_STATIC,new Method(OWNER,"createLooped",new String[0],branchLeaf));
        code=method.visitCode();code.visitRegister(3);code.visitTypeStmt(Op.NEW_INSTANCE,0,0,branchLeaf);
        code.visitConstStmt(Op.CONST,1,0);code.visitConstStmt(Op.CONST,2,3);var loopStart=new DexLabel();var loopEnd=new DexLabel();
        code.visitLabel(loopStart);code.visitJumpStmt(Op.IF_GE,1,2,loopEnd);code.visitStmt2R1N(Op.ADD_INT_LIT8,1,1,1);code.visitJumpStmt(Op.GOTO,-1,-1,loopStart);code.visitLabel(loopEnd);
        code.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{0},new Method("Ljava/lang/Object;","<init>",new String[0],"V"));
        code.visitMethodStmt(Op.INVOKE_STATIC,new int[]{1},new Method("Ljava/lang/Integer;","valueOf",new String[]{"I"},"Ljava/lang/Integer;"));code.visitStmt1R(Op.MOVE_RESULT_OBJECT,1);
        code.visitFieldStmt(Op.IPUT_OBJECT,1,0,new Field(branchBase,"payload","Ljava/lang/Object;"));code.visitStmt1R(Op.RETURN_OBJECT,0);code.visitEnd();method.visitEnd();

        method=type.visitMethod(DexConstants.ACC_PUBLIC|DexConstants.ACC_STATIC,new Method(OWNER,"createSwitched",new String[]{"I"},branchLeaf));
        code=method.visitCode();code.visitRegister(3);code.visitTypeStmt(Op.NEW_INSTANCE,0,0,branchLeaf);code.visitConstStmt(Op.CONST_STRING,1,"other");
        var zeroBranch=new DexLabel();var oneBranch=new DexLabel();var switchJoin=new DexLabel();code.visitPackedSwitchStmt(Op.PACKED_SWITCH,2,0,new DexLabel[]{zeroBranch,oneBranch});
        code.visitJumpStmt(Op.GOTO,-1,-1,switchJoin);code.visitLabel(zeroBranch);code.visitConstStmt(Op.CONST_STRING,1,"zero");code.visitJumpStmt(Op.GOTO,-1,-1,switchJoin);
        code.visitLabel(oneBranch);code.visitConstStmt(Op.CONST_STRING,1,"one");code.visitLabel(switchJoin);
        code.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{0},new Method("Ljava/lang/Object;","<init>",new String[0],"V"));
        code.visitFieldStmt(Op.IPUT_OBJECT,1,0,new Field(branchBase,"payload","Ljava/lang/Object;"));code.visitStmt1R(Op.RETURN_OBJECT,0);code.visitEnd();method.visitEnd();

        String exported="Lrecord/ExportedGroup;",factory="Lrecord/GroupFactory;";
        var exportedType=file.visit(DexConstants.ACC_PUBLIC,exported,"Ljava/lang/Object;",null);
        exportedType.visitField(DexConstants.ACC_PUBLIC,new Field(exported,"value","I"),null).visitEnd();exportedType.visitEnd();
        var factoryType=file.visit(DexConstants.ACC_PUBLIC,factory,"Ljava/lang/Object;",null);
        var samePackageFactory=factoryType.visitMethod(DexConstants.ACC_PUBLIC|DexConstants.ACC_STATIC,new Method(factory,"create",new String[0],exported));
        var factoryCode=samePackageFactory.visitCode();factoryCode.visitRegister(1);factoryCode.visitTypeStmt(Op.NEW_INSTANCE,0,0,exported);
        factoryCode.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{0},new Method("Ljava/lang/Object;","<init>",new String[0],"V"));
        factoryCode.visitStmt1R(Op.RETURN_OBJECT,0);factoryCode.visitEnd();samePackageFactory.visitEnd();factoryType.visitEnd();
        method=type.visitMethod(DexConstants.ACC_PUBLIC|DexConstants.ACC_STATIC,new Method(OWNER,"createExported",new String[0],exported));
        code=method.visitCode();code.visitRegister(2);code.visitTypeStmt(Op.NEW_INSTANCE,0,0,exported);
        code.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{0},new Method("Ljava/lang/Object;","<init>",new String[0],"V"));
        code.visitConstStmt(Op.CONST,1,73);code.visitFieldStmt(Op.IPUT,1,0,new Field(exported,"value","I"));
        code.visitStmt1R(Op.RETURN_OBJECT,0);code.visitEnd();method.visitEnd();

        String policy="Lfixture/Policy;",identity="Lfixture/Identity;";
        file.visit(DexConstants.ACC_PUBLIC|DexConstants.ACC_ABSTRACT|DexConstants.ACC_ENUM,policy,"Ljava/lang/Enum;",null).visitEnd();
        var enumType=file.visit(DexConstants.ACC_PUBLIC|DexConstants.ACC_FINAL|DexConstants.ACC_ENUM,identity,policy,null);
        var enumConstructor=enumType.visitMethod(DexConstants.ACC_PUBLIC|DexConstants.ACC_CONSTRUCTOR,new Method(identity,"<init>",new String[0],"V"));
        var enumCode=enumConstructor.visitCode();enumCode.visitRegister(3);
        enumCode.visitConstStmt(Op.CONST_STRING,0,"IDENTITY");enumCode.visitConstStmt(Op.CONST,1,0);
        enumCode.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{2,0,1},new Method("Ljava/lang/Enum;","<init>",new String[]{"Ljava/lang/String;","I"},"V"));
        enumCode.visitStmt0R(Op.RETURN_VOID);enumCode.visitEnd();enumConstructor.visitEnd();enumType.visitEnd();
        method=type.visitMethod(DexConstants.ACC_PUBLIC|DexConstants.ACC_STATIC,new Method(OWNER,"createEnum",new String[0],policy));
        code=method.visitCode();code.visitRegister(1);code.visitTypeStmt(Op.NEW_INSTANCE,0,0,identity);
        code.visitMethodStmt(Op.INVOKE_DIRECT,new int[]{0},new Method(identity,"<init>",new String[0],"V"));
        code.visitStmt1R(Op.RETURN_OBJECT,0);code.visitEnd();method.visitEnd();

        String group = "Lfixture/OptimizedGroup;";
        var groupType = file.visit(0, group, "Ljava/lang/Object;", null);
        groupType.visitField(DexConstants.ACC_PUBLIC, new Field(group, "value", "I"), null).visitEnd();
        groupType.visitEnd(); // R8 removed this class's constructor entirely.
        method = type.visitMethod(DexConstants.ACC_PUBLIC | DexConstants.ACC_STATIC, new Method(OWNER, "createGroup", new String[0], group));
        code = method.visitCode(); code.visitRegister(2);
        code.visitTypeStmt(Op.NEW_INSTANCE, 0, 0, group);
        code.visitMethodStmt(Op.INVOKE_DIRECT, new int[]{0}, new Method("Ljava/lang/Object;", "<init>", new String[0], "V"));
        code.visitConstStmt(Op.CONST, 1, 43);
        code.visitFieldStmt(Op.IPUT, 1, 0, new Field(group, "value", "I"));
        code.visitStmt1R(Op.RETURN_OBJECT, 0); code.visitEnd(); method.visitEnd();

        method = type.visitMethod(DexConstants.ACC_PUBLIC | DexConstants.ACC_STATIC, new Method(OWNER, "caught", new String[0], "I"));
        code = method.visitCode(); code.visitRegister(1);
        var start = new DexLabel(); var end = new DexLabel(); var handler = new DexLabel();
        code.visitLabel(start);
        code.visitTypeStmt(Op.NEW_INSTANCE, 0, 0, "Ljava/lang/IllegalStateException;");
        code.visitMethodStmt(Op.INVOKE_DIRECT, new int[]{0}, new Method("Ljava/lang/IllegalStateException;", "<init>", new String[0], "V"));
        code.visitStmt1R(Op.THROW, 0); code.visitLabel(end);
        code.visitLabel(handler); code.visitStmt1R(Op.MOVE_EXCEPTION, 0);
        code.visitConstStmt(Op.CONST, 0, 7); code.visitStmt1R(Op.RETURN, 0);
        code.visitTryCatch(start, end, new DexLabel[]{handler}, new String[]{"Ljava/lang/IllegalStateException;"});
        code.visitEnd(); method.visitEnd();

        method = type.visitMethod(DexConstants.ACC_PUBLIC | DexConstants.ACC_STATIC, new Method(OWNER, "monitor", new String[0], "I"));
        code = method.visitCode(); code.visitRegister(2);
        code.visitConstStmt(Op.CONST_CLASS, 0, new DexType(OWNER)); code.visitStmt1R(Op.MONITOR_ENTER, 0);
        start = new DexLabel(); end = new DexLabel(); handler = new DexLabel();
        code.visitLabel(start); code.visitTypeStmt(Op.NEW_INSTANCE, 1, 0, "Ljava/lang/IllegalStateException;");
        code.visitMethodStmt(Op.INVOKE_DIRECT, new int[]{1}, new Method("Ljava/lang/IllegalStateException;", "<init>", new String[0], "V"));
        code.visitStmt1R(Op.THROW, 1); code.visitLabel(end);
        code.visitLabel(handler); code.visitStmt1R(Op.MOVE_EXCEPTION, 1); code.visitStmt1R(Op.MONITOR_EXIT, 0);
        code.visitConstStmt(Op.CONST, 1, 9); code.visitStmt1R(Op.RETURN, 1);
        code.visitTryCatch(start, end, new DexLabel[]{handler}, new String[]{null});
        code.visitEnd(); method.visitEnd(); type.visitEnd(); file.visitEnd();
        return file;
    }
    public static void main(String[] args) throws Exception {
        Path root = Path.of(args[0]); Files.createDirectories(root);
        var normalized=DexConstructorNormalizer.reader(new NodeReader(fixture()));
        int[] lifecycle={0,0};
        normalized.accept(new DexFileVisitor(){
            @Override public DexClassVisitor visit(int access,String name,String parent,String[] interfaces){return new DexClassVisitor(){
                @Override public DexMethodVisitor visitMethod(int flags,Method method){lifecycle[0]++;return new DexMethodVisitor(){
                    @Override public void visitEnd(){lifecycle[1]++;}
                };}
            };}
        });
        check(lifecycle[0]>0&&lifecycle[0]==lifecycle[1],"Nested DEX transformations preserve one method-end callback per visited method");
        Path target = root.resolve("fixture.jar"); Files.deleteIfExists(target);
        try (var fs = FileSystems.newFileSystem(URI.create("jar:" + target.toUri()), Map.of("create", "true"))) {
            Dex2jar.from(normalized).skipExceptions(false).to(fs.getPath("/"));
        }
        JvmFrameRepair.repair(target.toFile());
        try (var loader = new URLClassLoader(new URL[]{target.toUri().toURL()}, JvmConversionRegression.class.getClassLoader())) {
            Class<?> type = loader.loadClass("fixture.Result");
            Object instance = type.getMethod("create").invoke(null);
            check(instance.getClass() == type && type.getField("value").getInt(instance) == 42,
                    "Optimized DEX retains the allocated business type and initialized field value");
            Object group = type.getMethod("createGroup").invoke(null);
            var groupValue = group.getClass().getDeclaredField("value"); groupValue.setAccessible(true);
            check(group.getClass().getName().equals("fixture.OptimizedGroup") && groupValue.getInt(group) == 43 &&
                    group.getClass().getDeclaredConstructors()[0].isSynthetic(),
                    "A removed trivial constructor is restored without losing the allocated class or inlined field writes");
            Object exported=type.getMethod("createExported").invoke(null);
            check(exported.getClass().getName().equals("record.ExportedGroup")&&exported.getClass().getField("value").getInt(exported)==73,
                    "A public optimized type remains constructible from both its own and another package");
            var cause=new IllegalStateException("fixture");
            var createdFailure=(RuntimeException)type.getMethod("createFailure",Throwable.class).invoke(null,cause);
            check(createdFailure.getClass().getName().equals("fixture.RemovedLeaf")&&createdFailure.getCause()==cause,
                    "Nested allocations, register aliases and multi-level constructors retain the original exception cause");
            var policyValue=(Enum<?>)type.getMethod("createEnum").invoke(null);
            check(policyValue.name().equals("IDENTITY")&&policyValue.ordinal()==0&&policyValue.getDeclaringClass().getName().equals("fixture.Policy"),
                    "An inlined enum parent constructor preserves its name, ordinal and declaring enum type");
            Object wide=type.getMethod("createWide",long.class,double.class).invoke(null,42L,0.25d);
            check(wide.getClass().getName().equals("fixture.WideLeaf")&&wide.getClass().getField("value").getLong(wide)==42L&&
                    wide.getClass().getField("fraction").getDouble(wide)==0.25d,
                    "Restored forwarding constructors preserve long and double argument slots and ancestor initialization");
            Object branched=type.getMethod("createBranched",String.class).invoke(null,"chosen");
            check(branched.getClass().getName().equals("fixture.BranchLeaf")&&branched.getClass().getField("payload").get(branched).equals("chosen"),
                    "An allocation before a conditional retains its concrete type through the non-null branch and inherited field write");
            Object fallback=type.getMethod("createBranched",String.class).invoke(null,new Object[]{null});
            check(fallback.getClass()==branched.getClass()&&fallback.getClass().getField("payload").get(fallback).equals("fallback"),
                    "The alternate branch preserves the same allocation and its actual selected value");
            Object looped=type.getMethod("createLooped").invoke(null);
            check(looped.getClass()==branched.getClass()&&looped.getClass().getField("payload").get(looped).equals(3),
                    "A loop fixed point preserves the original allocation until its constructor and field initialization");
            var switched=new ArrayList<Object>();for(int selection:new int[]{0,1,9}){Object item=type.getMethod("createSwitched",int.class).invoke(null,selection);switched.add(item.getClass().getField("payload").get(item));}
            check(switched.equals(List.of("zero","one","other")),"Packed switch targets and default paths retain their selected values after allocation merging");
            check(type.getMethod("caught").invoke(null).equals(7), "DEX catch handlers execute after translation");
            check(type.getMethod("monitor").invoke(null).equals(9), "DEX finally releases its monitor on exceptions");
            var repeated = java.util.concurrent.CompletableFuture.supplyAsync(() -> {
                try { return type.getMethod("monitor").invoke(null); } catch (Exception failure) { throw new RuntimeException(failure); }
            });
            check(repeated.get(3, java.util.concurrent.TimeUnit.SECONDS).equals(9), "Another thread can enter the translated monitor after an exception");
        }
        if (args.length > 2) {
            System.setProperty("tv.spider.dataDir", root.resolve("wex-runtime").toString());
            var spider = new ExternalJarLoader(new DesktopApplication()).createSpider(Path.of(args[2]).toUri().toString(), "csp_WexAiGuLuGuard");
            var field = spider.getClass().getDeclaredField("classLoader"); field.setAccessible(true);
            Class<?> group = Class.forName("com.github.catvod.spider.WexAiGuLu$SourceGroup", false, (ClassLoader)field.get(spider));
            check(group.getDeclaredConstructors().length == 1 && group.getDeclaredConstructors()[0].isSynthetic(),
                    "Real WangErXiao Gulu passes JVM verification with its R8-removed SourceGroup constructor restored");
        }
        if (args.length > 1) {
            System.setProperty("tv.spider.dataDir", root.resolve("reference-runtime").toString());
            var spider = new ExternalJarLoader(new DesktopApplication()).createSpider(Path.of(args[1]).toUri().toString(), "csp_Gulu");
            var field = spider.getClass().getDeclaredField("classLoader"); field.setAccessible(true);
            Class<?> result = Class.forName("com.github.catvod.spider.merge.c.c", false, (ClassLoader) field.get(spider));
            check(result.getDeclaredMethods().length > 0, "Real Xiaosa Result methods pass JVM verification after constructor and frame repair");
        }
        System.out.println(checks + " JVM conversion checks passed");
        System.exit(0); // Reference initializers may start their own non-daemon Android worker pools.
    }
}
