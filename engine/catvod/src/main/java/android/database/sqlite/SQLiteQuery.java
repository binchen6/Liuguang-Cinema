package android.database.sqlite;

public final class SQLiteQuery extends SQLiteProgram {
    SQLiteQuery(SQLiteDatabase database,String sql,String[] args) {super(database,sql,args);}
    android.database.MatrixCursor readRows() {return withProgram(()->database.rows(sql,arguments()));}
    boolean databaseIsOpen() {return database.isOpen();}
}
