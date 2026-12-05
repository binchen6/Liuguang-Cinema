package android.graphics.drawable;

/** Shape values retained for headless source initialization; no Android rasterizer is advertised. */
public class GradientDrawable extends Drawable {
    private int color,strokeWidth,strokeColor;
    private float cornerRadius;
    public GradientDrawable() { }
    public void setColor(int value) {color=value;}
    public void setCornerRadius(float value) {cornerRadius=value;}
    public void setStroke(int width,int value) {strokeWidth=width;strokeColor=value;}
    @Override public ConstantState getConstantState() {
        int savedColor=color,savedWidth=strokeWidth,savedStroke=strokeColor;float savedRadius=cornerRadius;
        return new ConstantState(){public Drawable newDrawable(){var shape=new GradientDrawable();shape.setColor(savedColor);shape.setStroke(savedWidth,savedStroke);shape.setCornerRadius(savedRadius);return shape;}};
    }
}
