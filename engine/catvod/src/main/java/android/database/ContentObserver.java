package android.database;
public abstract class ContentObserver {
    private final android.os.Handler handler;
    public ContentObserver(android.os.Handler handler) { this.handler=handler; }
    public boolean deliverSelfNotifications() { return false; }
    public void onChange(boolean selfChange) { }
    public void onChange(boolean selfChange,android.net.Uri uri) { onChange(selfChange); }
    public final void dispatchChange(boolean selfChange) {
        if(handler==null)onChange(selfChange);else handler.post(()->onChange(selfChange));
    }
}
