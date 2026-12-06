package android.graphics;

public class Paint {
    public static final int ANTI_ALIAS_FLAG = 1;
    public enum Style { FILL, STROKE, FILL_AND_STROKE }
    public Paint() {}
    public Paint(int flags) {}
    public void setColor(int color) {}
    public void setAlpha(int a) {}
    public void setAntiAlias(boolean aa) {}
    public void setStyle(Style style) {}
    public void setStrokeWidth(float width) {}
    public void setTextSize(float textSize) {}
    private Shader shader;
    public Shader setShader(Shader shader) { this.shader = shader; return shader; }
    public Shader getShader() { return shader; }
    public float measureText(String text) { return text == null ? 0f : text.length() * 12f; }
}
