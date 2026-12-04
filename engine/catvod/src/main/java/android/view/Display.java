package android.view;

/** Stable headless viewport for catalog layout calculations; no native window is created. */
public class Display {
    public int getWidth() { return 1280; }
    public int getHeight() { return 720; }
    public int getRotation() { return 0; }
    public void getSize(android.graphics.Point point) { point.set(getWidth(), getHeight()); }
    public void getRealSize(android.graphics.Point point) { getSize(point); }
    public void getMetrics(android.util.DisplayMetrics metrics) {
        metrics.widthPixels = getWidth(); metrics.heightPixels = getHeight();
        metrics.density = 1; metrics.scaledDensity = 1; metrics.densityDpi = 160;
    }
    public void getRealMetrics(android.util.DisplayMetrics metrics) { getMetrics(metrics); }
}
