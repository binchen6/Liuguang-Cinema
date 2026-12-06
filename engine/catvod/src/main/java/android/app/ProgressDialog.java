package android.app;

import android.content.Context;

public class ProgressDialog extends AlertDialog {
    public static final int STYLE_SPINNER = 0;
    public static final int STYLE_HORIZONTAL = 1;
    private int progress;
    private int max = 100;

    public ProgressDialog(Context context) { super(context); }
    public ProgressDialog(Context context, int theme) { super(context); }
    public void setProgressStyle(int style) { }
    public void setIndeterminate(boolean indeterminate) { }
    public void setMessage(CharSequence message) { }
    public void setTitle(CharSequence title) { }
    public void setCancelable(boolean flag) { }
    public void setCanceledOnTouchOutside(boolean cancel) { }
    public void setMax(int max) { this.max = max; }
    public int getMax() { return max; }
    public void setProgress(int value) { this.progress = value; }
    public int getProgress() { return progress; }
    public void show() { }
    public static ProgressDialog show(Context context, CharSequence title, CharSequence message) { return new ProgressDialog(context); }
    public static ProgressDialog show(Context context, CharSequence title, CharSequence message, boolean indeterminate) { return new ProgressDialog(context); }
    public static ProgressDialog show(Context context, CharSequence title, CharSequence message, boolean indeterminate, boolean cancelable) { return new ProgressDialog(context); }
}
