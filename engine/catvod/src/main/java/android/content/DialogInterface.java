package android.content;

public interface DialogInterface {
    void cancel();
    void dismiss();
    interface OnClickListener { void onClick(DialogInterface dialog, int which); }
    interface OnDismissListener { void onDismiss(DialogInterface dialog); }
    interface OnCancelListener { void onCancel(DialogInterface dialog); }
    interface OnShowListener { void onShow(DialogInterface dialog); }
    interface OnKeyListener {boolean onKey(DialogInterface dialog,int keyCode,android.view.KeyEvent event);}
}
