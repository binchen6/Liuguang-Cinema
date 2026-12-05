package android.content.pm;

/** Explicit signature bytes supplied by a caller, never a fabricated certificate for another app. */
public final class Signature {
    private final byte[] bytes;
    public Signature(byte[] value) {bytes=value.clone();}
    public Signature(String text) {bytes=java.util.HexFormat.of().parseHex(text);}
    public byte[] toByteArray() {return bytes.clone();}
    public String toCharsString() {return java.util.HexFormat.of().formatHex(bytes);}
    @Override public boolean equals(Object other) {return other instanceof Signature value&&java.util.Arrays.equals(bytes,value.bytes);}
    @Override public int hashCode() {return java.util.Arrays.hashCode(bytes);}
}
