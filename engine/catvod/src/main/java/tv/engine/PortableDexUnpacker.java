package tv.engine;

import java.io.IOException;
import java.io.InputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.security.MessageDigest;
import java.util.Arrays;
import java.util.List;
import java.util.zip.Adler32;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import javax.crypto.Cipher;
import javax.crypto.spec.IvParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/** Reads a recognized portable AES DEX envelope without loading or executing its Android library. */
final class PortableDexUnpacker {
    private static final int LIMIT = 32 * 1024 * 1024;
    private static final byte[] AES_SBOX_PREFIX = {
        0x63, 0x7c, 0x77, 0x7b, (byte)0xf2, 0x6b, 0x6f, (byte)0xc5,
        0x30, 0x01, 0x67, 0x2b, (byte)0xfe, (byte)0xd7, (byte)0xab, 0x76,
        (byte)0xca, (byte)0x82, (byte)0xc9, 0x7d, (byte)0xfa, 0x59, 0x47, (byte)0xf0
    };

    static byte[] unpack(ZipFile archive) throws IOException {
        ZipEntry payload = archive.getEntry("assets/hban.fuck");
        if (payload == null) return null;
        byte[] encrypted = read(archive, payload, LIMIT);
        if (encrypted.length == 0 || encrypted.length % 16 != 0)
            throw new IOException("Invalid packed DEX block length");
        for (String name : List.of("assets/huaban-x86.so", "assets/huaban-v8.so", "assets/huaban-v7.so")) {
            ZipEntry entry = archive.getEntry(name);
            if (entry == null) continue;
            byte[] library = read(archive, entry, 4 * 1024 * 1024);
            if (library.length < 4 || library[0] != 0x7f || library[1] != 'E' || library[2] != 'L' || library[3] != 'F') continue;
            // The recognized tiny-AES envelope places its 32-byte key and 16-byte IV before its tables.
            int attempts = 0;
            for (int offset = 80; offset <= library.length - AES_SBOX_PREFIX.length && attempts < 8; offset++) {
                if (!Arrays.equals(library, offset, offset + AES_SBOX_PREFIX.length, AES_SBOX_PREFIX, 0, AES_SBOX_PREFIX.length)) continue;
                attempts++;
                byte[] plain = decrypt(encrypted, Arrays.copyOfRange(library, offset - 80, offset - 48), Arrays.copyOfRange(library, offset - 48, offset - 32));
                if (plain != null) return plain;
            }
        }
        throw new IOException("Packed DEX envelope is not recognized or its integrity check failed");
    }

    private static byte[] decrypt(byte[] encrypted, byte[] key, byte[] iv) {
        try {
            Cipher probe = Cipher.getInstance("AES/CBC/NoPadding");
            probe.init(Cipher.DECRYPT_MODE, new SecretKeySpec(key, "AES"), new IvParameterSpec(iv));
            if (!magic(probe.doFinal(encrypted, 0, 16))) return null;
            Cipher cipher = Cipher.getInstance("AES/CBC/PKCS5Padding");
            cipher.init(Cipher.DECRYPT_MODE, new SecretKeySpec(key, "AES"), new IvParameterSpec(iv));
            byte[] plain = cipher.doFinal(encrypted);
            return validDex(plain) ? plain : null;
        } catch (Exception ignored) { return null; }
    }

    static boolean validDex(byte[] bytes) {
        if (bytes.length < 112 || bytes.length > LIMIT || !magic(bytes)) return false;
        ByteBuffer header = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN);
        if (header.getInt(32) != bytes.length || header.getInt(36) != 112 || header.getInt(40) != 0x12345678) return false;
        try {
            MessageDigest signature = MessageDigest.getInstance("SHA-1");
            signature.update(bytes, 32, bytes.length - 32);
            if (!MessageDigest.isEqual(Arrays.copyOfRange(bytes, 12, 32), signature.digest())) return false;
            Adler32 checksum = new Adler32();
            checksum.update(bytes, 12, bytes.length - 12);
            return Integer.toUnsignedLong(header.getInt(8)) == checksum.getValue();
        } catch (Exception ignored) { return false; }
    }

    private static boolean magic(byte[] bytes) {
        return bytes.length >= 8 && bytes[0] == 'd' && bytes[1] == 'e' && bytes[2] == 'x' && bytes[3] == '\n' &&
            bytes[4] == '0' && bytes[5] >= '0' && bytes[5] <= '9' && bytes[6] >= '0' && bytes[6] <= '9' && bytes[7] == 0;
    }

    private static byte[] read(ZipFile archive, ZipEntry entry, int limit) throws IOException {
        if (entry.getSize() < 0 || entry.getSize() > limit) throw new IOException("Packed DEX resource exceeds limit");
        try (InputStream input = archive.getInputStream(entry)) {
            byte[] bytes = input.readNBytes(limit + 1);
            if (bytes.length > limit) throw new IOException("Packed DEX resource exceeds limit");
            return bytes;
        }
    }
}
