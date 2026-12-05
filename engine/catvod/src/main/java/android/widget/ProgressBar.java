package android.widget;

import android.content.Context;
import android.util.AttributeSet;
import android.view.View;

/** Headless progress metadata; it never advances progress or signals completion. */
public class ProgressBar extends View {
    private int maximum = 100;
    private int progress;
    private boolean indeterminate;
    public ProgressBar(Context context) { super(context); }
    public ProgressBar(Context context, AttributeSet attributes) { this(context); }
    public ProgressBar(Context context, AttributeSet attributes, int style) { this(context); }
    public synchronized void setIndeterminate(boolean value) { indeterminate = value; }
    public synchronized boolean isIndeterminate() { return indeterminate; }
    public synchronized void setMax(int value) {
        maximum = Math.max(0, value);
        progress = Math.min(progress, maximum);
    }
    public synchronized int getMax() { return maximum; }
    public synchronized void setProgress(int value) {
        if (!indeterminate) progress = Math.max(0, Math.min(value, maximum));
    }
    public synchronized int getProgress() { return indeterminate ? 0 : progress; }
}
