package android.view;

import android.content.Context;

public class ViewGroup extends View implements ViewParent {
    private final java.util.List<View> children = new java.util.ArrayList<>();
    public ViewGroup() { }
    public ViewGroup(Context context) { super(context); }
    public void addView(View view) { addView(view, -1, view.getLayoutParams()); }
    public void addView(View view, int index) { addView(view, index, view.getLayoutParams()); }
    public void addView(View view, LayoutParams params) { addView(view, -1, params); }
    public void addView(View view, int index, LayoutParams params) {
        java.util.Objects.requireNonNull(view, "child");
        if (view.getParent() != null) throw new IllegalStateException("The child already has a parent");
        for (View ancestor = this; ancestor != null; ancestor = ancestor.getParent() instanceof View parent ? parent : null)
            if (ancestor == view) throw new IllegalArgumentException("A view cannot contain an ancestor");
        int position = index < 0 ? children.size() : index;
        children.add(position, view);
        if (params != null) view.setLayoutParams(params);
        view.setParent(this);
        onViewAdded(view);
    }
    protected void onViewAdded(View view) { }
    protected void onViewRemoved(View view) { }
    public void removeView(View view) {
        if (!children.remove(view)) return;
        view.setParent(null);
        onViewRemoved(view);
    }
    public void removeAllViews() {
        for (View view : java.util.List.copyOf(children)) removeView(view);
    }
    public int getChildCount() { return children.size(); }
    public View getChildAt(int index) { return index < 0 || index >= children.size() ? null : children.get(index); }
    public int indexOfChild(View view) { return children.indexOf(view); }
    @Override public <T extends View> T findViewById(int id) {
        T own = super.findViewById(id);
        if (own != null) return own;
        for (View child : children) { T found = child.findViewById(id); if (found != null) return found; }
        return null;
    }
    @Override public View findViewWithTag(Object tag) {
        View own = super.findViewWithTag(tag);
        if (own != null) return own;
        for (View child : children) { View found = child.findViewWithTag(tag); if (found != null) return found; }
        return null;
    }
    public static class LayoutParams {
        public static final int MATCH_PARENT = -1;
        public static final int WRAP_CONTENT = -2;
        public int width;
        public int height;
        public LayoutParams(int width, int height) { this.width = width; this.height = height; }
    }
    public static class MarginLayoutParams extends LayoutParams {
        public int leftMargin, topMargin, rightMargin, bottomMargin;
        private Integer startMargin, endMargin;
        public MarginLayoutParams(int width, int height) { super(width, height); }
        public void setMargins(int left, int top, int right, int bottom) {
            leftMargin = left; topMargin = top; rightMargin = right; bottomMargin = bottom;
        }
        public void setMarginStart(int value) { startMargin = value; }
        public void setMarginEnd(int value) { endMargin = value; }
        public int getMarginStart() { return startMargin == null ? leftMargin : startMargin; }
        public int getMarginEnd() { return endMargin == null ? rightMargin : endMargin; }
    }
}
