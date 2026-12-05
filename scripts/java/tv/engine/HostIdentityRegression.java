package tv.engine;

import android.content.*;
import android.provider.Settings;
import java.nio.file.*;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.*;

/** Profile isolation, process persistence and concurrent creation of the host's own identifier. */
public final class HostIdentityRegression {
    private static int checks;
    private static void check(boolean value,String label){if(!value)throw new AssertionError(label);checks++;System.out.println("PASS "+label);}
    private static Context context(Path path,String name) {
        return new Context(){@Override public java.io.File getFilesDir(){return path.toFile();}@Override public String getPackageName(){return name;}};
    }
    private static String id(ContentResolver resolver){return Settings.Secure.getString(resolver,Settings.Secure.ANDROID_ID);}
    private static String hash(String value)throws Exception{return HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(value.getBytes(StandardCharsets.UTF_8)));}
    private static Process child(Path profile,String packageName,Path report)throws Exception {
        Path java=Path.of(System.getProperty("java.home"),"bin","java.exe");if(!Files.exists(java))java=java.resolveSibling("java");
        return new ProcessBuilder(java.toString(),"-cp",System.getProperty("java.class.path"),HostIdentityRegression.class.getName(),"--read",profile.toString(),packageName,report.toString())
                .redirectErrorStream(true).redirectOutput(report.resolveSibling(report.getFileName()+".log").toFile()).start();
    }
    private static void finished(Process process)throws Exception {
        if(!process.waitFor(15,TimeUnit.SECONDS)){process.destroyForcibly();throw new AssertionError("Identity child timed out");}
        if(process.exitValue()!=0)throw new AssertionError("Identity child failed");
    }
    public static void main(String[] args)throws Exception {
        if(args[0].equals("--read")){Files.writeString(Path.of(args[3]),hash(id(context(Path.of(args[1]),args[2]).getContentResolver())));return;}
        Path output=Path.of(args[0]).toAbsolutePath();Files.createDirectories(output);Path root=Files.createTempDirectory(output,"identity-");
        var own=context(root.resolve("first"),"tv.desktop");var resolver=own.getContentResolver();String original=id(resolver);
        check(original!=null&&original.matches("[0-9a-f]{16}"),"The desktop profile receives a random 64-bit installation identifier");
        check(id(own.getContentResolver()).equals(original)&&id(resolver).equals(original),"Repeated resolver instances retain the persisted identifier");
        check(id(new ContextWrapper(own).getContentResolver()).equals(original),"Context wrappers preserve the base profile scope");
        check(!id(context(root.resolve("second"),"tv.desktop").getContentResolver()).equals(original),"Independent data directories have independent installation identities");
        check(!id(context(root.resolve("first"),"fixture.other-host").getContentResolver()).equals(original),"Application scopes do not share their installation identity");
        check(Settings.Secure.getString(resolver,"adb_enabled")==null&&Settings.Secure.getString(resolver,"unknown")==null,
                "Unavailable Android system settings are not manufactured from the installation identifier");
        check(id(new ContentResolver())==null&&id(null)==null,"A resolver without an owning profile cannot borrow global application state");
        var pool=Executors.newFixedThreadPool(8);
        try {
            var reads=new ArrayList<Future<String>>();for(int i=0;i<64;i++)reads.add(pool.submit(()->id(own.getContentResolver())));
            for(var read:reads)if(!read.get(5,TimeUnit.SECONDS).equals(original))throw new AssertionError("Concurrent identity changed");
            check(true,"Concurrent resolver reads return one stable identifier");
            var start=new CountDownLatch(1);Path fresh=root.resolve("thread-created");var created=new ArrayList<Future<String>>();
            for(int i=0;i<8;i++)created.add(pool.submit(()->{start.await();return id(context(fresh,"tv.desktop").getContentResolver());}));start.countDown();
            var identifiers=new HashSet<String>();for(var read:created)identifiers.add(read.get(5,TimeUnit.SECONDS));
            check(identifiers.size()==1,"Concurrent first creation publishes exactly one profile identity");
        }finally{pool.shutdownNow();pool.awaitTermination(3,TimeUnit.SECONDS);}
        Path persisted=root.resolve("persisted.sha");finished(child(own.getFilesDir().toPath(),own.getPackageName(),persisted));
        check(Files.readString(persisted).equals(hash(original)),"A fresh JVM reads the same persisted identity without exposing its value in logs");
        Path simultaneous=root.resolve("process-created"),a=root.resolve("a.sha"),b=root.resolve("b.sha");
        var first=child(simultaneous,"tv.desktop",a);var second=child(simultaneous,"tv.desktop",b);finished(first);finished(second);
        check(Files.readString(a).equals(Files.readString(b)),"Separate JVMs racing first creation retain one committed identity");
        Path corrupt=root.resolve("corrupt");var invalid=context(corrupt,"tv.desktop");id(invalid.getContentResolver());Path file;
        try(var files=Files.list(corrupt.resolve("host/identities"))){file=files.filter(p->p.toString().endsWith(".id")).findFirst().orElseThrow();}
        Files.writeString(file,"broken");boolean rejected=false;try{id(invalid.getContentResolver());}catch(IllegalStateException expected){rejected=expected.getCause() instanceof java.io.IOException;}
        check(rejected&&Files.readString(file).equals("broken"),"Corrupt persisted identities fail explicitly and are never silently replaced");
        check(id(resolver).equals(original),"Another profile's corruption does not change a valid captured resolver");
        System.out.println(checks+" host identity checks passed");
    }
}
