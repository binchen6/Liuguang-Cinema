package android.database.sqlite;

final class SQLiteDirectCursorDriver implements SQLiteCursorDriver {
    private final SQLiteDatabase database;
    private final String sql,editTable;
    private SQLiteQuery query;
    SQLiteDirectCursorDriver(SQLiteDatabase database,String sql,String editTable) {this.database=database;this.sql=sql;this.editTable=editTable;}
    @Override public android.database.Cursor query(SQLiteDatabase.CursorFactory factory,String[] args) {
        query=new SQLiteQuery(database,sql,args);
        try {
            var cursor=factory==null?new SQLiteCursor(database,this,editTable,query):factory.newCursor(database,this,editTable,query);
            if(cursor==null)throw new SQLiteException("Cursor factory returned null");return cursor;
        } catch(RuntimeException error){query.close();throw error;}
    }
    @Override public void cursorDeactivated() { }
    @Override public void cursorRequeried(android.database.Cursor cursor) { }
    @Override public void cursorClosed() {query=null;}
    @Override public void setBindArguments(String[] args) {
        if(query==null)throw new IllegalStateException("Cursor query is closed");query.clearBindings();query.bindAllArgsAsStrings(args);
    }
}
