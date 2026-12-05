package android.view;

import android.content.Context;

public class View {
    public static final int NO_ID = -1;
    private static final java.util.concurrent.atomic.AtomicInteger NEXT_ID = new java.util.concurrent.atomic.AtomicInteger(1);
    public interface OnClickListener { void onClick(View view); }
    public interface OnFocusChangeListener { void onFocusChange(View view, boolean hasFocus); }
    public interface OnTouchListener { boolean onTouch(View view, MotionEvent event); }
    public interface OnKeyListener { boolean onKey(View view, int keyCode, KeyEvent event); }
    public interface OnLongClickListener { boolean onLongClick(View view); }
    private OnClickListener clickListener;
    private OnFocusChangeListener focusListener;
    private OnTouchListener touchListener;
    private OnKeyListener keyListener;
    private OnLongClickListener longClickListener;
    private ViewParent parent;
    private final Context context;
    private int id = NO_ID;
    private Object tag;
    private ViewGroup.LayoutParams layoutParams;
    public View() { this(null); }
    public View(Context context) { this.context = context; }
    public Context getContext() { return context; }
    public int getId() { return id; }
    public void setId(int value) { id = value; }
    public static int generateViewId() {
        return NEXT_ID.getAndUpdate(value -> value >= 0x00ffffff ? 1 : value + 1);
    }
    public void setTag(Object value) { tag = value; }
    public Object getTag() { return tag; }
    @SuppressWarnings("unchecked") public <T extends View> T findViewById(int value) {
        return value != NO_ID && id == value ? (T)this : null;
    }
    public View findViewWithTag(Object value) { return value != null && value.equals(tag) ? this : null; }
    public void setLayoutParams(ViewGroup.LayoutParams value) { layoutParams = value; }
    public ViewGroup.LayoutParams getLayoutParams() { return layoutParams; }
    public ViewParent getParent() { return parent; }
    public void setParent(ViewParent value) { parent = value; }
    public void setOnClickListener(OnClickListener value) { clickListener = value; }
    public void setOnFocusChangeListener(OnFocusChangeListener value) { focusListener = value; }
    public void setOnTouchListener(OnTouchListener value) { touchListener = value; }
    public void setOnKeyListener(OnKeyListener value) { keyListener = value; }
    public void setOnLongClickListener(OnLongClickListener value) { longClickListener = value; }
}
