package android.graphics.drawable;

public class Drawable {
    public abstract static class ConstantState {
        public abstract Drawable newDrawable();
        public Drawable newDrawable(android.content.res.Resources resources) {return newDrawable();}
        public int getChangingConfigurations() {return 0;}
    }
    public ConstantState getConstantState() {return null;}
    public int getIntrinsicWidth(){return -1;}
    public int getIntrinsicHeight(){return -1;}
    private int[] state = new int[0];
    public boolean setState(int[] value) {
        int[] next = value == null ? new int[0] : value.clone();
        if (java.util.Arrays.equals(state, next)) return false;
        state = next;
        return onStateChange(next);
    }
    public int[] getState() { return state.clone(); }
    public boolean isStateful() { return false; }
    protected boolean onStateChange(int[] value) { return false; }
    public Drawable getCurrent() { return this; }
}
