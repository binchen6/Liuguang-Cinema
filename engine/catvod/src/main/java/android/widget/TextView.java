package android.widget;

import android.content.Context;
import android.view.View;

/** Headless text metadata. This does not render a widget or synthesize user input. */
public class TextView extends View {
    public interface OnEditorActionListener {boolean onEditorAction(TextView view,int actionId,android.view.KeyEvent event);}
    private OnEditorActionListener editorActionListener;
    private CharSequence text = "";
    private CharSequence hint;
    public TextView(Context context) { super(context); }
    public void setText(CharSequence value) { text = value == null ? "" : value; }
    public CharSequence getText() { return text; }
    public int length() { return getText().length(); }
    public void setHint(CharSequence value) { hint = value; }
    public CharSequence getHint() { return hint; }
    public void setOnEditorActionListener(OnEditorActionListener listener){editorActionListener=listener;}
}
