package android.widget;

import android.content.Context;

/** Layout metadata for headless adapter initialization; no UI events are generated. */
public class ScrollView extends FrameLayout {
    private boolean fillViewport;
    public ScrollView(Context context) { super(context); }
    public void setFillViewport(boolean value) { fillViewport = value; }
    public boolean isFillViewport() { return fillViewport; }
}
