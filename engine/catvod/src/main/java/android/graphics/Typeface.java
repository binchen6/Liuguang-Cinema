package android.graphics;

/** Logical font metadata without pulling in java.desktop / java.awt.Font. */
public final class Typeface {
    public static final int NORMAL = 0, BOLD = 1, ITALIC = 2, BOLD_ITALIC = 3;
    public static final Typeface DEFAULT = new Typeface("Dialog", NORMAL), DEFAULT_BOLD = new Typeface("Dialog", BOLD);
    public static final Typeface SANS_SERIF = new Typeface("SansSerif", NORMAL), SERIF = new Typeface("Serif", NORMAL), MONOSPACE = new Typeface("Monospaced", NORMAL);
    private final String family;
    private final int style;

    private Typeface(String family, int style) {
        this.family = family == null ? "Dialog" : family;
        this.style = style & 3;
    }

    public static Typeface create(Typeface family, int style) {
        return new Typeface(family == null ? "Dialog" : family.family, style);
    }

    public static Typeface create(String family, int style) {
        return new Typeface(family == null ? "Dialog" : family, style);
    }

    public static Typeface defaultFromStyle(int style) {
        return create(DEFAULT, style);
    }

    public int getStyle() { return style; }
    public boolean isBold() { return (style & BOLD) != 0; }
    public boolean isItalic() { return (style & ITALIC) != 0; }
}
