package android.database.sqlite;

public final class SQLiteStatement extends SQLiteProgram {
    SQLiteStatement(SQLiteDatabase database,String sql,Object[] args) {super(database,sql,args);}
    public void execute() {withProgram(()->{database.execute(sql,arguments());return null;});}
    public int executeUpdateDelete() {return withProgram(()->database.changedRows(sql,arguments()));}
    public long executeInsert() {return withProgram(()->database.insertedRow(sql,arguments()));}
    public long simpleQueryForLong() {
        return withProgram(()->{try(var rows=database.rows(sql,arguments())){if(!rows.moveToFirst())throw new SQLiteDoneException("Query returned no rows");return rows.getLong(0);}});
    }
    public String simpleQueryForString() {
        return withProgram(()->{try(var rows=database.rows(sql,arguments())){if(!rows.moveToFirst())throw new SQLiteDoneException("Query returned no rows");return rows.getString(0);}});
    }
}
