package android.graphics;

/** Logical font metadata backed by the JVM's actual font selection. */
public final class Typeface {
    public static final int NORMAL=0,BOLD=1,ITALIC=2,BOLD_ITALIC=3;
    public static final Typeface DEFAULT=new Typeface("Dialog",NORMAL),DEFAULT_BOLD=new Typeface("Dialog",BOLD);
    public static final Typeface SANS_SERIF=new Typeface("SansSerif",NORMAL),SERIF=new Typeface("Serif",NORMAL),MONOSPACE=new Typeface("Monospaced",NORMAL);
    private final java.awt.Font font;
    private Typeface(String family,int style){font=new java.awt.Font(family,style&3,1);}
    public static Typeface create(Typeface family,int style){return new Typeface(family==null?"Dialog":family.font.getFamily(),style);}
    public static Typeface create(String family,int style){return new Typeface(family==null?"Dialog":family,style);}
    public static Typeface defaultFromStyle(int style){return create(DEFAULT,style);}
    public int getStyle(){return font.getStyle();}
    public boolean isBold(){return font.isBold();}
    public boolean isItalic(){return font.isItalic();}
}
