package android.graphics.drawable;

/** Ordered Android state specifications: positive states required, negative states absent. */
public class StateListDrawable extends DrawableContainer {
    private final java.util.List<int[]> specifications = new java.util.ArrayList<>();
    public void addState(int[] states, Drawable drawable) {
        if (drawable == null) return;
        specifications.add(states == null ? new int[0] : states.clone());
        addChild(drawable);
        onStateChange(getState());
    }
    @Override public boolean isStateful() { return true; }
    @Override protected boolean onStateChange(int[] states) {
        for (int i = 0; i < specifications.size(); i++) {
            boolean matches = true;
            for (int required : specifications.get(i)) {
                if (required == 0) break;
                boolean present = false;
                for (int state : states) if (state == Math.abs(required)) { present = true; break; }
                if (present != (required > 0)) { matches = false; break; }
            }
            if (matches) return selectDrawable(i);
        }
        return selectDrawable(-1);
    }
}
