package android.database;
public class CursorIndexOutOfBoundsException extends IndexOutOfBoundsException {
    public CursorIndexOutOfBoundsException(int index,int size) { super("Cursor index "+index+" outside size "+size); }
    public CursorIndexOutOfBoundsException(String message) { super(message); }
}
