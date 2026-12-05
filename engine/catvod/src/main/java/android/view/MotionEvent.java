package android.view;

/** Single-pointer event values. Creating a view or listener never creates or dispatches input. */
public final class MotionEvent {
    public static final int ACTION_DOWN=0,ACTION_UP=1,ACTION_MOVE=2,ACTION_CANCEL=3;
    public static final int ACTION_MASK=255,ACTION_POINTER_DOWN=5,ACTION_POINTER_UP=6;
    private final long downTime,eventTime;
    private int action;
    private float x,y;
    private final int metaState;
    private boolean recycled;
    private MotionEvent(long downTime,long eventTime,int action,float x,float y,int metaState) {
        this.downTime=downTime;this.eventTime=eventTime;this.action=action;this.x=x;this.y=y;this.metaState=metaState;
    }
    public static MotionEvent obtain(long downTime,long eventTime,int action,float x,float y,int metaState) {
        return new MotionEvent(downTime,eventTime,action,x,y,metaState);
    }
    public static MotionEvent obtain(MotionEvent source) {
        source.check();return obtain(source.downTime,source.eventTime,source.action,source.x,source.y,source.metaState);
    }
    private void check() {if(recycled)throw new IllegalStateException("MotionEvent is recycled");}
    public int getAction() {check();return action;}
    public int getActionMasked() {return getAction()&ACTION_MASK;}
    public int getActionIndex() {return (getAction()>>8)&255;}
    public void setAction(int value) {check();action=value;}
    public long getDownTime() {check();return downTime;}
    public long getEventTime() {check();return eventTime;}
    public int getMetaState() {check();return metaState;}
    public float getX() {check();return x;}
    public float getY() {check();return y;}
    public void setLocation(float x,float y) {check();this.x=x;this.y=y;}
    public void offsetLocation(float dx,float dy) {setLocation(getX()+dx,getY()+dy);}
    public void recycle() {if(recycled)throw new IllegalStateException("MotionEvent is already recycled");recycled=true;}
}
