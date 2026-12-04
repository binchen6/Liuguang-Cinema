package tv.engine;

import java.nio.file.*;
import java.nio.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;
import javax.crypto.*;
import javax.crypto.spec.*;

/** Pure fixture checks plus an optional user-supplied packed DEX archive. No source credentials are printed. */
public class PortableDexRegression {
    static int checks;
    static void check(boolean ok, String name) { if (!ok) throw new AssertionError(name); checks++; System.out.println("PASS " + name); }
    static Path archive(Path root, byte[] dex, boolean damage) throws Exception {
        byte[] lib=new byte[256], key=new byte[32], iv=new byte[16]; Arrays.fill(key,(byte)23); Arrays.fill(iv,(byte)42);
        lib[0]=0x7f; lib[1]='E';lib[2]='L';lib[3]='F';
        System.arraycopy(key,0,lib,48,32); System.arraycopy(iv,0,lib,80,16);
        byte[] sbox=HexFormat.of().parseHex("637c777bf26b6fc53001672bfed7ab76ca82c97dfa5947f0"); System.arraycopy(sbox,0,lib,128,sbox.length);
        Cipher cipher=Cipher.getInstance("AES/CBC/PKCS5Padding"); cipher.init(Cipher.ENCRYPT_MODE,new SecretKeySpec(key,"AES"),new IvParameterSpec(iv));
        byte[] encrypted=cipher.doFinal(dex); if(damage) encrypted[0]^=1;
        Path zip=Files.createTempFile(root,"envelope-",".zip");
        try(var out=new ZipOutputStream(Files.newOutputStream(zip))) {
            out.putNextEntry(new ZipEntry("assets/hban.fuck"));out.write(encrypted);out.closeEntry();
            out.putNextEntry(new ZipEntry("assets/huaban-x86.so"));out.write(lib);out.closeEntry();
        }
        return zip;
    }
    public static void main(String[] args) throws Exception {
        Path root=Path.of(args[0]); Files.createDirectories(root); System.setProperty("tv.spider.dataDir",root.resolve("runtime").toString());
        byte[] dex=new byte[112];System.arraycopy(new byte[]{'d','e','x','\n','0','3','5',0},0,dex,0,8);
        var header=ByteBuffer.wrap(dex).order(ByteOrder.LITTLE_ENDIAN);header.putInt(32,dex.length);header.putInt(36,112);header.putInt(40,0x12345678);
        var sha=MessageDigest.getInstance("SHA-1");sha.update(dex,32,dex.length-32);System.arraycopy(sha.digest(),0,dex,12,20);
        var adler=new Adler32();adler.update(dex,12,dex.length-12);header.putInt(8,(int)adler.getValue());
        check(PortableDexUnpacker.validDex(dex),"DEX fixture integrity");
        try(var zip=new ZipFile(archive(root,dex,false).toFile())) {check(Arrays.equals(dex,PortableDexUnpacker.unpack(zip)),"Portable AES envelope decodes without executing SO");}
        boolean rejected=false;try(var zip=new ZipFile(archive(root,dex,true).toFile())){PortableDexUnpacker.unpack(zip);}catch(java.io.IOException expected){rejected=true;}
        check(rejected,"Damaged ciphertext is rejected"); dex[40]^=1;check(!PortableDexUnpacker.validDex(dex),"Damaged DEX signature is rejected");
        var viewport=(android.view.WindowManager)new android.content.Context().getSystemService("window"); var point=new android.graphics.Point();viewport.getDefaultDisplay().getSize(point);
        check(point.x==1280&&point.y==720,"Headless Android catalog viewport");
        if(args.length>1) {
            try(var zip=new ZipFile(args[1])) {check(PortableDexUnpacker.validDex(PortableDexUnpacker.unpack(zip)),"User reference payload passes full DEX integrity");}
            var loader=new ExternalJarLoader(new DesktopApplication());
            var spider=loader.createSpider(Path.of(args[1]).toUri().toString(),"csp_FirstAidCAT");spider.init(new DesktopApplication(),"");
            check(spider.homeContent(false).contains("list"),"Packed reference loads CAT alias and executes catalog serialization");
            Path cache=root.resolve("runtime/jar-cache/jvm");boolean casePair=false;
            try(var jars=Files.list(cache)) {for(Path p:jars.filter(f->f.toString().endsWith("-portable-v3.jar")).toList()) try(var zip=new ZipFile(p.toFile())) {
                casePair=zip.getEntry("com/github/catvod/spider/merge/P0/e.class")!=null&&zip.getEntry("com/github/catvod/spider/merge/p0/e.class")!=null;
            }}
            check(casePair,"Actual loader preserves both case-sensitive class names on Windows");
        }
        System.out.println(checks+" Java checks passed");
    }
}
