package android.database;

public interface Cursor extends java.io.Closeable {
    int FIELD_TYPE_NULL=0,FIELD_TYPE_INTEGER=1,FIELD_TYPE_FLOAT=2,FIELD_TYPE_STRING=3,FIELD_TYPE_BLOB=4;
    int getCount();int getPosition();boolean move(int offset);boolean moveToPosition(int position);
    boolean moveToFirst();boolean moveToLast();boolean moveToNext();boolean moveToPrevious();
    boolean isFirst();boolean isLast();boolean isBeforeFirst();boolean isAfterLast();
    int getColumnIndex(String name);int getColumnIndexOrThrow(String name);String getColumnName(int index);String[] getColumnNames();int getColumnCount();
    byte[] getBlob(int column);String getString(int column);void copyStringToBuffer(int column,CharArrayBuffer buffer);
    short getShort(int column);int getInt(int column);long getLong(int column);float getFloat(int column);double getDouble(int column);int getType(int column);boolean isNull(int column);
    void deactivate();boolean requery();void close();boolean isClosed();
    void registerContentObserver(ContentObserver observer);void unregisterContentObserver(ContentObserver observer);
    void registerDataSetObserver(DataSetObserver observer);void unregisterDataSetObserver(DataSetObserver observer);
    void setNotificationUri(android.content.ContentResolver resolver,android.net.Uri uri);
    boolean getWantsAllOnMoveCalls();android.os.Bundle getExtras();android.os.Bundle respond(android.os.Bundle extras);
}
