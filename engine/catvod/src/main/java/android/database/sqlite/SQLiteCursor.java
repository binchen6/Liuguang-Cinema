package android.database.sqlite;

import android.database.*;

/** A real SQLite query snapshot with explicit refresh and retained query lifetime. */
public class SQLiteCursor extends AbstractWindowedCursor {
    private final SQLiteCursorDriver driver;
    private final SQLiteQuery query;
    private MatrixCursor rows;
    public SQLiteCursor(SQLiteDatabase database,SQLiteCursorDriver driver,String editTable,SQLiteQuery query) {this(driver,editTable,query);}
    public SQLiteCursor(SQLiteCursorDriver driver,String editTable,SQLiteQuery query) {this.driver=driver;this.query=query;rows=query.readRows();}
    @Override public int getCount() {return rows.getCount();}
    @Override public String[] getColumnNames() {return rows.getColumnNames();}
    @Override public boolean onMove(int oldPosition,int newPosition) {return rows.moveToPosition(newPosition);}
    private void positioned() {checkPosition();}
    @Override public String getString(int column) {positioned();return rows.getString(column);}
    @Override public byte[] getBlob(int column) {positioned();return rows.getBlob(column);}
    @Override public short getShort(int column) {positioned();return rows.getShort(column);}
    @Override public int getInt(int column) {positioned();return rows.getInt(column);}
    @Override public long getLong(int column) {positioned();return rows.getLong(column);}
    @Override public float getFloat(int column) {positioned();return rows.getFloat(column);}
    @Override public double getDouble(int column) {positioned();return rows.getDouble(column);}
    @Override public int getType(int column) {positioned();return rows.getType(column);}
    @Override public boolean isNull(int column) {positioned();return rows.isNull(column);}
    public SQLiteDatabase getDatabase() {return query.database;}
    public void setSelectionArguments(String[] args) {driver.setBindArguments(args);}
    @Override public boolean requery() {
        if(isClosed()||!query.databaseIsOpen())return false;
        try {
            MatrixCursor refreshed=query.readRows();rows.close();rows=refreshed;mPos=-1;driver.cursorRequeried(this);return super.requery();
        } catch(android.database.SQLException error){return false;}
    }
    @Override public void deactivate() {super.deactivate();driver.cursorDeactivated();}
    @Override public void close() {
        if(isClosed())return;
        try{super.close();}finally{try{rows.close();}finally{try{query.close();}finally{driver.cursorClosed();}}}
    }
}
