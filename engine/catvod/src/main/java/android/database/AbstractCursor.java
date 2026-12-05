package android.database;

import java.util.*;

/** Cursor positioning and lifecycle shared by real query results and explicit in-memory cursors. */
public abstract class AbstractCursor implements Cursor {
    protected int mPos=-1;
    private boolean closed;
    private final List<DataSetObserver> dataObservers=new ArrayList<>();
    private final List<ContentObserver> contentObservers=new ArrayList<>();
    private android.net.Uri notificationUri;
    @Override public int getPosition() { return mPos; }
    @Override public boolean move(int offset) { return moveToPosition(mPos+offset); }
    @Override public boolean moveToPosition(int position) {
        if(closed)throw new IllegalStateException("Cursor is closed");
        int count=getCount();
        if(position>=count){mPos=count;return false;}
        if(position<0){mPos=-1;return false;}
        if(position==mPos)return true;
        if(!onMove(mPos,position)){mPos=-1;return false;}
        mPos=position;return true;
    }
    public boolean onMove(int oldPosition,int newPosition) { return true; }
    @Override public boolean moveToFirst() { return moveToPosition(0); }
    @Override public boolean moveToLast() { return moveToPosition(getCount()-1); }
    @Override public boolean moveToNext() { return moveToPosition(mPos+1); }
    @Override public boolean moveToPrevious() { return moveToPosition(mPos-1); }
    @Override public boolean isFirst() { return getCount()!=0&&mPos==0; }
    @Override public boolean isLast() { return getCount()!=0&&mPos==getCount()-1; }
    @Override public boolean isBeforeFirst() { return getCount()==0||mPos==-1; }
    @Override public boolean isAfterLast() { return getCount()==0||mPos==getCount(); }
    @Override public int getColumnCount() { return getColumnNames().length; }
    @Override public String getColumnName(int index) { return getColumnNames()[index]; }
    @Override public int getColumnIndex(String name) {
        if(name==null)return -1;
        String[] columns=getColumnNames();
        for(int i=0;i<columns.length;i++)if(columns[i].equalsIgnoreCase(name))return i;
        int period=name.lastIndexOf('.');
        if(period>=0)for(int i=0;i<columns.length;i++)if(columns[i].equalsIgnoreCase(name.substring(period+1)))return i;
        return -1;
    }
    @Override public int getColumnIndexOrThrow(String name) {
        int index=getColumnIndex(name);if(index<0)throw new IllegalArgumentException("Unknown cursor column: "+name);return index;
    }
    @Override public void copyStringToBuffer(int column,CharArrayBuffer buffer) {
        String text=getString(column);int length=text==null?0:text.length();
        if(buffer.data==null||buffer.data.length<length)buffer.data=new char[length];
        if(length>0)text.getChars(0,length,buffer.data,0);buffer.sizeCopied=length;
    }
    protected void checkPosition() {
        if(closed)throw new IllegalStateException("Cursor is closed");
        if(mPos<0||mPos>=getCount())throw new CursorIndexOutOfBoundsException(mPos,getCount());
    }
    @Override public void deactivate() { for(var observer:List.copyOf(dataObservers))observer.onInvalidated(); }
    @Override public boolean requery() {
        if(closed)return false;mPos=-1;for(var observer:List.copyOf(dataObservers))observer.onChanged();return true;
    }
    @Override public void close() {
        if(closed)return;closed=true;deactivate();contentObservers.clear();dataObservers.clear();
    }
    @Override public boolean isClosed() { return closed; }
    @Override public void registerDataSetObserver(DataSetObserver observer) { register(dataObservers,observer); }
    @Override public void unregisterDataSetObserver(DataSetObserver observer) { dataObservers.remove(observer); }
    @Override public void registerContentObserver(ContentObserver observer) { register(contentObservers,observer); }
    @Override public void unregisterContentObserver(ContentObserver observer) { contentObservers.remove(observer); }
    private static <T> void register(List<T> observers,T value) {
        if(value==null)throw new IllegalArgumentException("Observer is null");
        if(observers.contains(value))throw new IllegalStateException("Observer is already registered");observers.add(value);
    }
    @Override public void setNotificationUri(android.content.ContentResolver resolver,android.net.Uri uri) { notificationUri=uri; }
    public android.net.Uri getNotificationUri() { return notificationUri; }
    @Override public boolean getWantsAllOnMoveCalls() { return false; }
    @Override public android.os.Bundle getExtras() { return new android.os.Bundle(); }
    @Override public android.os.Bundle respond(android.os.Bundle extras) { return new android.os.Bundle(); }
}
