package android.graphics.drawable;

/** Drawable metadata backed by the caller's actual pixel bitmap. */
public class BitmapDrawable extends Drawable {
    private final android.graphics.Bitmap bitmap;
    public BitmapDrawable(android.content.res.Resources resources,android.graphics.Bitmap bitmap){this.bitmap=bitmap;}
    public BitmapDrawable(android.graphics.Bitmap bitmap){this(null,bitmap);}
    public android.graphics.Bitmap getBitmap(){return bitmap;}
    @Override public int getIntrinsicWidth(){return bitmap==null?-1:bitmap.getWidth();}
    @Override public int getIntrinsicHeight(){return bitmap==null?-1:bitmap.getHeight();}
    @Override public ConstantState getConstantState(){return new ConstantState(){public Drawable newDrawable(){return new BitmapDrawable(bitmap);}};}
}
