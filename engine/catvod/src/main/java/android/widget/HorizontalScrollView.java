package android.widget;

public class HorizontalScrollView extends FrameLayout {
    private boolean fillViewport;
    public HorizontalScrollView(android.content.Context context) {super(context);}
    public void setFillViewport(boolean value) {fillViewport=value;}
    public boolean isFillViewport() {return fillViewport;}
}
