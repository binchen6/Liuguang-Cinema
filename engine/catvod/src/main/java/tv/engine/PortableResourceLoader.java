package tv.engine;

import com.google.gson.JsonParser;
import com.googlecode.d2j.Method;
import com.googlecode.d2j.reader.DexFileReader;
import com.googlecode.d2j.reader.Op;
import com.googlecode.d2j.visitors.*;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import java.io.*;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.ZipFile;

/** Resolves the public resource manifest declared by a recognized AMNS wrapper.
 * Reads DEX metadata only: no wrapper initialization, JNI or ARM library execution.
 */
final class PortableResourceLoader {
    record Descriptor(List<String> manifests, String userAgent) { }
    private static final int LIMIT = 32 * 1024 * 1024;

    static Descriptor describe(File archive) throws IOException {
        try (var zip = new ZipFile(archive)) {
            var entry = zip.getEntry("classes.dex");
            if (entry == null) return null;
            var markers = new LinkedHashSet<String>();
            for (var entries=zip.entries();entries.hasMoreElements();) {
                String name=entries.nextElement().getName();
                if (name.matches("assets/[A-Za-z0-9_-]{1,80}\\.bin"))
                    markers.add(name.substring(7,name.length()-4));
            }
            if (markers.isEmpty() || markers.size()>8) return null;
            byte[] dex;
            try(var input=zip.getInputStream(entry)) { dex=input.readNBytes(LIMIT+1); }
            if(dex.length>LIMIT) throw new IOException("Portable wrapper DEX exceeds limit");
            var reader=new DexFileReader(dex);
            if(!reader.getClassNames().contains("Lcom/github/catvod/spider/NativeAmns;")) return null;
            var manifestMethods=new ArrayList<List<String>>();
            reader.accept(new DexFileVisitor() {
                @Override public DexClassVisitor visit(int access,String name,String parent,String[] interfaces) {
                    return new DexClassVisitor() {
                        @Override public DexMethodVisitor visitMethod(int flags,Method method) {
                            if((flags & 8)==0 || !method.getReturnType().equals("Lorg/json/JSONObject;")) return null;
                            var constants=new ArrayList<String>();manifestMethods.add(constants);
                            return new DexMethodVisitor() {
                                @Override public DexCodeVisitor visitCode() {
                                    return new DexCodeVisitor() {
                                        @Override public void visitConstStmt(Op op,int register,Object value) {
                                            if(value instanceof String text && text.length()<=4096) constants.add(text);
                                        }
                                    };
                                }
                            };
                        }
                    };
                }
            },DexFileReader.SKIP_DEBUG|DexFileReader.SKIP_ANNOTATION);
            Descriptor result=null;
            for(var constants:manifestMethods) for(String marker:markers) {
                if(!constants.contains(marker+".jar") || !constants.contains("User-Agent")) continue;
                var urls=new LinkedHashSet<String>();
                String userAgent=constants.stream().filter(s->s.startsWith("Mozilla/")).findFirst().orElse("");
                if(userAgent.isEmpty()) continue;
                for(String value:constants) if(httpLocation(value) && value.endsWith("/")) urls.add(value+marker);
                if(urls.isEmpty() || urls.size()>4) continue;
                Descriptor candidate=new Descriptor(List.copyOf(urls),userAgent);
                if(result!=null && !result.equals(candidate)) throw new IOException("Ambiguous portable resource metadata");
                result=candidate;
            }
            if(result==null) throw new IOException("Portable resource wrapper metadata is not supported");
            return result;
        } catch(RuntimeException malformed) { throw new IOException("Invalid portable resource wrapper metadata",malformed); }
    }

    static File resolve(File archive,File cache,OkHttpClient http) throws IOException {
        Descriptor descriptor=describe(archive);
        if(descriptor==null) return archive;
        Files.createDirectories(cache.toPath());
        IOException failure=null;
        for(String endpoint:descriptor.manifests()) try {
            byte[] manifest=download(http,endpoint,descriptor.userAgent(),64*1024);
            var root=JsonParser.parseString(new String(manifest,StandardCharsets.UTF_8)).getAsJsonObject();
            String md5=root.get("md5").getAsString().toLowerCase(Locale.ROOT);
            String url=root.get("url").getAsString();
            if(!md5.matches("[0-9a-f]{32}") || !httpLocation(url)) throw new IOException("Invalid portable resource manifest");
            File target=new File(cache,md5+".jar");
            if(target.isFile() && target.length()<=LIMIT && digest(Files.readAllBytes(target.toPath())).equals(md5)) {
                validate(target);return target;
            }
            byte[] bytes=download(http,url,descriptor.userAgent(),LIMIT);
            if(!digest(bytes).equals(md5)) throw new IOException("Portable resource checksum mismatch");
            Path temporary=Files.createTempFile(cache.toPath(),"resource-",".tmp");
            try {
                Files.write(temporary,bytes);validate(temporary.toFile());
                Files.move(temporary,target.toPath(),StandardCopyOption.REPLACE_EXISTING);
            } finally {Files.deleteIfExists(temporary);}
            return target;
        } catch(IOException error) {failure=error;}
          catch(RuntimeException malformed) {failure=new IOException("Invalid portable resource manifest",malformed);}
        throw failure==null?new IOException("Portable resource manifest unavailable"):failure;
    }

    private static void validate(File file)throws IOException {
        try(var zip=new ZipFile(file)) {
            if(PortableDexUnpacker.unpackPayload(zip)==null) throw new IOException("Portable resource contains no recognized payload");
        }
    }
    private static String digest(byte[] bytes)throws IOException {
        try{return HexFormat.of().formatHex(MessageDigest.getInstance("MD5").digest(bytes));}
        catch(java.security.NoSuchAlgorithmException impossible){throw new IOException(impossible);}
    }
    private static byte[] download(OkHttpClient http,String url,String userAgent,int limit)throws IOException {
        var request=new Request.Builder().url(url).header("User-Agent",userAgent).get().build();
        try(var response=http.newCall(request).execute()) {
            if(!response.isSuccessful() || response.body()==null) throw new IOException("Portable resource HTTP status "+response.code());
            if(response.body().contentLength()>limit) throw new IOException("Portable resource exceeds size limit");
            try(var input=response.body().byteStream()) {
                byte[] bytes=input.readNBytes(limit+1);
                if(bytes.length>limit) throw new IOException("Portable resource exceeds size limit");
                return bytes;
            }
        }
    }
    private static boolean httpLocation(String text) {
        try {
            URI uri=URI.create(text);
            return ("https".equalsIgnoreCase(uri.getScheme()) || "http".equalsIgnoreCase(uri.getScheme())) &&
                    uri.getHost()!=null && uri.getRawUserInfo()==null && uri.getRawFragment()==null;
        } catch(IllegalArgumentException invalid){return false;}
    }
}
