package tv.engine;

import android.content.res.AssetManager;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.util.*;
import java.util.zip.*;

/** Verifies real source resources and loader isolation, including archives without directory entries. */
public final class AssetAccessRegression {
    private static int checks;
    private static void check(boolean value,String name) {
        if(!value)throw new AssertionError(name);checks++;System.out.println("PASS "+name);
    }
    private static Path archive(Path root,String name,Map<String,String> entries)throws Exception {
        Path target=root.resolve(name);
        try(var zip=new ZipOutputStream(Files.newOutputStream(target))) {
            for(var entry:entries.entrySet()) {zip.putNextEntry(new ZipEntry(entry.getKey()));zip.write(entry.getValue().getBytes(StandardCharsets.UTF_8));zip.closeEntry();}
        }
        return target;
    }
    private static String text(AssetManager assets,String name)throws Exception {
        try(var input=assets.open(name)) {return new String(input.readAllBytes(),StandardCharsets.UTF_8);}
    }
    public static void main(String[] args)throws Exception {
        Path root=Path.of(args[0]);Files.createDirectories(root);
        Path parentJar=archive(root,"parent.jar",Map.of("assets/shared.txt","parent","assets/parent-only.txt","private-to-parent"));
        Path a=archive(root,"a.jar",Map.of("assets/shared.txt","source-a","assets/nested/one.txt","one","assets/nested/deeper/two.txt","two","assets/empty.bin",""));
        Path b=archive(root,"b.jar",Map.of("assets/shared.txt","source-b"));
        var thread=Thread.currentThread();ClassLoader previous=thread.getContextClassLoader();
        try(var parent=new URLClassLoader(new URL[]{parentJar.toUri().toURL()},previous);
            var first=new URLClassLoader(new URL[]{a.toUri().toURL()},parent);
            var second=new URLClassLoader(new URL[]{b.toUri().toURL()},parent)) {
            thread.setContextClassLoader(first);var firstAssets=new AssetManager();
            thread.setContextClassLoader(second);var secondAssets=new AssetManager();
            check(text(firstAssets,"shared.txt").equals("source-a")&&text(secondAssets,"shared.txt").equals("source-b"),
                    "Each source reads its own asset, even when the parent has an identically named resource");
            boolean missing=false;try{firstAssets.open("parent-only.txt");}catch(FileNotFoundException expected){missing=true;}
            check(missing,"A missing source asset cannot silently fall back to another source or an empty success stream");
            check(Arrays.equals(firstAssets.list(""),new String[]{"empty.bin","nested","shared.txt"})&&
                    Arrays.equals(firstAssets.list("nested"),new String[]{"deeper","one.txt"}),
                    "ZIP asset listing returns direct children without requiring explicit directory entries");
            check(firstAssets.list("absent").length==0&&text(firstAssets,"empty.bin").isEmpty(),
                    "An absent directory and an explicitly empty asset retain different read semantics");
            boolean invalid=true;
            for(String path:List.of("../shared.txt","/shared.txt","C:/private","nested\\one.txt","nested//one.txt","nested/./one.txt","bad\0name")) {
                try{firstAssets.open(path);invalid=false;}catch(IOException expected){}
            }
            check(invalid,"Asset names cannot escape their resource namespace through absolute paths or traversal");
            boolean mode=false;try{firstAssets.open("shared.txt",99);}catch(IllegalArgumentException expected){mode=true;}
            check(mode,"Unknown asset access modes fail explicitly");
            var background=java.util.concurrent.CompletableFuture.supplyAsync(()->{try{return text(firstAssets,"shared.txt");}catch(Exception error){throw new RuntimeException(error);}});
            check(background.get(3,java.util.concurrent.TimeUnit.SECONDS).equals("source-a"),
                    "A captured asset manager keeps its source identity on a different worker thread");
            var base=new android.content.Context(){@Override public AssetManager getAssets(){return firstAssets;}};
            check(text(new android.content.ContextWrapper(base).getAssets(),"shared.txt").equals("source-a"),
                    "Context wrappers preserve their base context's asset scope");
        } finally {thread.setContextClassLoader(previous);}
        Path directory=root.resolve("directory");Files.createDirectories(directory.resolve("assets/nested"));Files.writeString(directory.resolve("assets/nested/text.txt"),"directory-data");
        try(var loader=new URLClassLoader(new URL[]{directory.toUri().toURL()},previous)) {
            thread.setContextClassLoader(loader);var assets=new AssetManager();
            check(text(assets,"nested/text.txt").equals("directory-data")&&Arrays.equals(assets.list("nested"),new String[]{"text.txt"}),
                    "Directory-backed source assets preserve the same open and list contract");
        } finally {thread.setContextClassLoader(previous);}
        var remote=new ClassLoader(previous){@Override public URL getResource(String name){try{return URI.create("https://fixture.invalid/asset").toURL();}catch(Exception e){throw new RuntimeException(e);}}};
        thread.setContextClassLoader(remote);
        try {boolean rejected=false;try{new AssetManager().open("shared.txt");}catch(IOException expected){rejected=true;}
            check(rejected,"Asset reads cannot become an undeclared remote request");
        } finally {thread.setContextClassLoader(previous);}
        System.out.println(checks+" source asset checks passed");
    }
}
