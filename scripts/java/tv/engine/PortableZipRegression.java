package tv.engine;

import java.io.*;
import java.nio.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;

public final class PortableZipRegression {
    static int checks;
    static void check(boolean value, String name) { if (!value) throw new AssertionError(name); checks++; System.out.println("PASS " + name); }
    static byte[] dex() throws Exception {
        byte[] data = new byte[112];
        System.arraycopy(new byte[]{'d','e','x','\n','0','3','5',0},0,data,0,8);
        var header=ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
        header.putInt(32,112);header.putInt(36,112);header.putInt(40,0x12345678);
        var sha=MessageDigest.getInstance("SHA-1");sha.update(data,32,data.length-32);System.arraycopy(sha.digest(),0,data,12,20);
        var adler=new Adler32();adler.update(data,12,data.length-12);header.putInt(8,(int)adler.getValue());
        return data;
    }
    static byte[] nested(byte[] content, boolean secondary) throws Exception {
        var bytes=new ByteArrayOutputStream();
        try(var zip=new ZipOutputStream(bytes)) {
            var entry=new ZipEntry("classes.dex");entry.setMethod(ZipEntry.STORED);entry.setSize(content.length);
            var crc=new CRC32();crc.update(content);entry.setCrc(crc.getValue());
            zip.putNextEntry(entry);zip.write(content);zip.closeEntry();
            if(secondary) {zip.putNextEntry(new ZipEntry("classes2.dex"));zip.write(content);zip.closeEntry();}
        }
        return bytes.toByteArray();
    }
    static Path envelope(Path root, byte[] payload) throws Exception {
        byte[] data=payload.clone();
        for(int i=0;i<data.length;i++)data[i]=switch(data[i]){case 1->6;case 6->1;case 2->5;case 5->2;default->data[i];};
        return container(root,data);
    }
    static Path rotatedEnvelope(Path root, byte[] payload) throws Exception {
        byte[] data=payload.clone();
        for(int i=0;i<data.length;i++) {
            int value=Byte.toUnsignedInt(data[i]);value=(((value<<1)|(value>>>7))&255)^0x5f;
            data[i]=(byte)switch(value){case 2->9;case 9->2;case 4->8;case 8->4;default->value;};
        }
        return container(root,data);
    }
    static Path container(Path root,byte[] data)throws Exception {
        return container(root,data,"assets/independent-name.guard");
    }
    static Path container(Path root,byte[] data,String name)throws Exception {
        var file=Files.createTempFile(root,"portable-zip-",".jar");
        try(var zip=new ZipOutputStream(Files.newOutputStream(file))){zip.putNextEntry(new ZipEntry(name));zip.write(data);zip.closeEntry();}
        return file;
    }
    static Path splitKeyEnvelope(Path root,byte[] payload)throws Exception {
        byte[] data=new byte[payload.length+32],key=new byte[16];new Random(41).nextBytes(data);new Random(61).nextBytes(key);
        byte[] mask=HexFormat.of().parseHex("34753737626077706c6d6f6d6a6b6b78");
        for(int i=0;i<16;i++)data[i<8?i:data.length-24+i]=(byte)(key[i]^mask[i]);
        for(int i=0;i<payload.length;i++)data[16+i]=(byte)(payload[i]^key[i&15]^i);
        return container(root,data,"assets/independent-name.amns");
    }
    static boolean rejects(Path file) throws Exception {
        try(var zip=new ZipFile(file.toFile())) {PortableDexUnpacker.unpack(zip);return false;}catch(IOException expected){return true;}
    }
    public static void main(String[] args) throws Exception {
        Path root=Path.of(args[0]);Files.createDirectories(root);byte[] dex=dex();byte[] zip=nested(dex,false);
        try(var source=new ZipFile(envelope(root,zip).toFile())) {
            check(Arrays.equals(dex,PortableDexUnpacker.unpack(source)),"A substituted ZIP restores a checksum-verified DEX without native execution or a hardcoded asset name");
        }
        byte[] badCrc=zip.clone();badCrc[41+60]^=1;
        check(rejects(envelope(root,badCrc)),"A damaged nested entry fails its ZIP CRC check");
        byte[] badDex=dex.clone();badDex[40]^=1;
        check(rejects(envelope(root,nested(badDex,false))),"An intact ZIP cannot conceal a damaged DEX signature");
        check(rejects(envelope(root,nested(dex,true))),"Unsupported multidex cannot silently discard secondary classes");
        byte[] badDirectory=zip.clone();badDirectory[badDirectory.length-12]=2;
        check(rejects(envelope(root,badDirectory)),"A mismatched directory entry count is rejected");
        try(var source=new ZipFile(rotatedEnvelope(root,zip).toFile())) {
            check(Arrays.equals(dex,PortableDexUnpacker.unpack(source)),"A composed substitution, XOR and rotation ZIP restores a verified DEX");
        }
        check(rejects(rotatedEnvelope(root,badCrc)),"A composed envelope cannot hide a corrupt nested CRC");
        try(var source=new ZipFile(splitKeyEnvelope(root,zip).toFile())) {
            check(Arrays.equals(dex,PortableDexUnpacker.unpack(source)),"A split-key envelope restores a verified ZIP and DEX without an Android loader or native execution");
        }
        check(rejects(splitKeyEnvelope(root,badCrc)),"Split-key restoration rejects a nested CRC failure");
        check(rejects(splitKeyEnvelope(root,nested(dex,true))),"Split-key restoration rejects an incomplete multidex conversion");
        byte[] badCentralCrc=zip.clone();
        for(int i=0;i<badCentralCrc.length-46;i++)if(ByteBuffer.wrap(badCentralCrc,i,4).order(ByteOrder.LITTLE_ENDIAN).getInt()==0x02014b50){badCentralCrc[i+16]^=1;break;}
        check(rejects(splitKeyEnvelope(root,badCentralCrc)),"An intact local entry cannot conceal a different CRC in the central directory");
        if(args.length>1)try(var source=new ZipFile(args[1])) {
            byte[] actual=PortableDexUnpacker.unpack(source);
            check(actual!=null&&PortableDexUnpacker.validDex(actual)&&actual.length>112,
                    "The supplied Fantaitang payload passes nested ZIP and complete DEX integrity checks");
        }
        if(args.length>2)try(var source=new ZipFile(args[2])) {
            byte[] actual=PortableDexUnpacker.unpack(source);
            check(actual!=null&&PortableDexUnpacker.validDex(actual)&&actual.length>112,
                    "The supplied WangErXiao payload passes every ZIP entry CRC and complete DEX integrity checks");
        }
        if(args.length>3)try(var source=new ZipFile(args[3])) {
            var actual=PortableDexUnpacker.unpackPayload(source);
            // The manifest can publish a newer DEX without changing the wrapper or native format.
            // Check the complete embedded length, SHA-1 and Adler32, not one historical build size.
            check(actual!=null&&PortableDexUnpacker.validDex(actual.dex())&&actual.dex().length>112,
                    "The supplied Aowu resource restores the complete checksum-verified DEX");
            check(actual.resources().containsKey("assets/my.html")&&actual.resources().containsKey("assets/awenc-v8.so")&&
                    !actual.resources().containsKey("META-INF/MANIFEST.MF"),
                    "Restored source assets survive the envelope boundary without copying archive signatures");
        }
        System.out.println(checks+" portable ZIP checks passed");
    }
}
