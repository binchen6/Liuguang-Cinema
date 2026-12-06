package android.view;

/** Explicit key event metadata; no OS key injection is performed. */
public class KeyEvent {
    public static final int ACTION_DOWN=0,ACTION_UP=1,ACTION_MULTIPLE=2;
    public static final int KEYCODE_BACK=4,KEYCODE_DPAD_UP=19,KEYCODE_DPAD_DOWN=20;
    public static final int KEYCODE_DPAD_LEFT=21,KEYCODE_DPAD_RIGHT=22,KEYCODE_DPAD_CENTER=23,KEYCODE_ENTER=66;
    private final long downTime,eventTime;
    private final int action,keyCode,repeatCount,metaState;
    public KeyEvent(int action,int keyCode) {this(0,0,action,keyCode,0,0);}
    public KeyEvent(long downTime,long eventTime,int action,int keyCode,int repeatCount) {this(downTime,eventTime,action,keyCode,repeatCount,0);}
    public KeyEvent(long downTime,long eventTime,int action,int keyCode,int repeatCount,int metaState) {
        this.downTime=downTime;this.eventTime=eventTime;this.action=action;this.keyCode=keyCode;this.repeatCount=repeatCount;this.metaState=metaState;
    }
    public int getAction() {return action;}
    public int getKeyCode() {return keyCode;}
    public int getRepeatCount() {return repeatCount;}
    public int getMetaState() {return metaState;}
    public long getDownTime() {return downTime;}
    public long getEventTime() {return eventTime;}

    public interface Callback {
        boolean onKeyDown(int keyCode, KeyEvent event);
        boolean onKeyLongPress(int keyCode, KeyEvent event);
        boolean onKeyUp(int keyCode, KeyEvent event);
        boolean onKeyMultiple(int keyCode, int count, KeyEvent event);
    }
}
