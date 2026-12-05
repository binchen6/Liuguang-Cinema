package android.widget;

import android.content.Context;
import android.util.AttributeSet;

/** Selection metadata. State changes are explicit; this host never creates click events. */
public abstract class CompoundButton extends Button implements Checkable {
    public interface OnCheckedChangeListener { void onCheckedChanged(CompoundButton button, boolean checked); }
    private boolean checked;
    private boolean broadcasting;
    private OnCheckedChangeListener listener;
    private OnCheckedChangeListener widgetListener;
    public CompoundButton(Context context) { super(context); }
    public CompoundButton(Context context, AttributeSet attributes) { this(context); }
    public CompoundButton(Context context, AttributeSet attributes, int style) { this(context); }
    @Override public boolean isChecked() { return checked; }
    @Override public void toggle() { setChecked(!checked); }
    @Override public void setChecked(boolean value) {
        if (checked == value) return;
        checked = value;
        if (broadcasting) return;
        broadcasting = true;
        try {
            if (listener != null) listener.onCheckedChanged(this, checked);
            if (widgetListener != null) widgetListener.onCheckedChanged(this, checked);
        } finally { broadcasting = false; }
    }
    public void setOnCheckedChangeListener(OnCheckedChangeListener value) { listener = value; }
    void setOnCheckedChangeWidgetListener(OnCheckedChangeListener value) { widgetListener = value; }
}
