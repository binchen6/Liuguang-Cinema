package android.graphics.drawable;

/** Preserves drawable selection metadata without rendering or synthesizing input. */
public class DrawableContainer extends Drawable {
    private final java.util.List<Drawable> children = new java.util.ArrayList<>();
    private int selected = -1;
    protected int addChild(Drawable child) { children.add(child); return children.size()-1; }
    public boolean selectDrawable(int index) {
        int next = index >= 0 && index < children.size() ? index : -1;
        if (selected == next) return false;
        selected = next;
        return true;
    }
    @Override public Drawable getCurrent() { return selected < 0 ? null : children.get(selected); }
}
