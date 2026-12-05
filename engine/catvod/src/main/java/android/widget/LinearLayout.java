package android.widget;

import android.content.Context;
import android.view.ViewGroup;

public class LinearLayout extends ViewGroup {
    public static final int HORIZONTAL = 0;
    public static final int VERTICAL = 1;
    private int orientation;
    private int gravity;
    public LinearLayout(Context context) { super(context); }
    public void setOrientation(int value) { orientation = value; }
    public int getOrientation() { return orientation; }
    public void setGravity(int value) { gravity = value; }
    public int getGravity() { return gravity; }
    public static class LayoutParams extends ViewGroup.MarginLayoutParams {
        public float weight;
        public int gravity = -1;
        public LayoutParams(int width, int height) { super(width, height); }
        public LayoutParams(int width, int height, float weight) { super(width, height); this.weight = weight; }
    }
}
