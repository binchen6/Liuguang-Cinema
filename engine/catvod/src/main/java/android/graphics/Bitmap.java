package android.graphics;

import java.io.ByteArrayOutputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.util.zip.CRC32;
import java.util.zip.Deflater;
import java.util.zip.DeflaterOutputStream;

/** Pure-Java Bitmap shim encoding RGBA PNG without java.desktop / javax.imageio. */
public final class Bitmap {
    public enum Config { ARGB_8888, RGB_565 }
    public enum CompressFormat { PNG, JPEG }
    private static final byte[] PNG_SIGNATURE = { (byte) 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private final int width;
    private final int height;
    private final int[] pixels;

    private Bitmap(int width, int height) {
        this.width = width;
        this.height = height;
        this.pixels = new int[width * height];
    }

    public static Bitmap createBitmap(int width, int height, Config config) {
        return new Bitmap(width, height);
    }

    public int getWidth() { return width; }
    public int getHeight() { return height; }
    public void setPixel(int x, int y, int color) { pixels[y * width + x] = color; }
    public int getPixel(int x, int y) { return pixels[y * width + x]; }

    public void setPixels(int[] source, int offset, int stride, int x, int y, int width, int height) {
        for (int row = 0; row < height; row++) {
            System.arraycopy(source, offset + row * stride, pixels, (y + row) * this.width + x, width);
        }
    }

    public boolean compress(CompressFormat format, int quality, OutputStream stream) throws IOException {
        if (stream == null || width <= 0 || height <= 0) return false;
        // Pure-Java lossless RGBA PNG writer (supports QR codes & spider bitmap helpers with zero AWT dependency).
        stream.write(PNG_SIGNATURE);

        ByteArrayOutputStream ihdr = new ByteArrayOutputStream(13);
        DataOutputStream ihdrOut = new DataOutputStream(ihdr);
        ihdrOut.writeInt(width);
        ihdrOut.writeInt(height);
        ihdrOut.writeByte(8); // bit depth
        ihdrOut.writeByte(6); // RGBA
        ihdrOut.writeByte(0); // compression
        ihdrOut.writeByte(0); // filter
        ihdrOut.writeByte(0); // interlace
        writeChunk(stream, "IHDR", ihdr.toByteArray());

        ByteArrayOutputStream idat = new ByteArrayOutputStream(Math.max(64, width * height));
        Deflater deflater = new Deflater(Deflater.DEFAULT_COMPRESSION);
        try (DeflaterOutputStream dos = new DeflaterOutputStream(idat, deflater)) {
            byte[] row = new byte[1 + width * 4];
            for (int y = 0; y < height; y++) {
                row[0] = 0; // filter type None
                int base = y * width;
                for (int x = 0; x < width; x++) {
                    int argb = pixels[base + x];
                    int i = 1 + x * 4;
                    row[i] = (byte) ((argb >>> 16) & 0xFF);
                    row[i + 1] = (byte) ((argb >>> 8) & 0xFF);
                    row[i + 2] = (byte) (argb & 0xFF);
                    row[i + 3] = (byte) ((argb >>> 24) & 0xFF);
                }
                dos.write(row);
            }
        } finally {
            deflater.end();
        }
        writeChunk(stream, "IDAT", idat.toByteArray());
        writeChunk(stream, "IEND", new byte[0]);
        stream.flush();
        return true;
    }

    private static void writeChunk(OutputStream out, String type, byte[] data) throws IOException {
        byte[] typeBytes = type.getBytes(java.nio.charset.StandardCharsets.US_ASCII);
        CRC32 crc = new CRC32();
        crc.update(typeBytes);
        crc.update(data);
        writeInt(out, data.length);
        out.write(typeBytes);
        out.write(data);
        writeInt(out, (int) crc.getValue());
    }

    private static void writeInt(OutputStream out, int value) throws IOException {
        out.write((value >>> 24) & 0xFF);
        out.write((value >>> 16) & 0xFF);
        out.write((value >>> 8) & 0xFF);
        out.write(value & 0xFF);
    }
}
