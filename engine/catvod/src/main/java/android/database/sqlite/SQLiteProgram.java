package android.database.sqlite;

/** Parameter binding and a retained database lifetime for compiled SQL. */
public abstract class SQLiteProgram extends SQLiteClosable {
    protected final SQLiteDatabase database;
    protected final String sql;
    private final Object[] bindings;
    protected SQLiteProgram(SQLiteDatabase database,String sql,Object[] arguments) {
        if(sql==null||sql.isBlank())throw new IllegalArgumentException("SQL is empty");
        this.database=database;this.sql=sql;database.acquireReference();
        try {
            bindings=new Object[database.parameterCount(sql)];
            if(arguments!=null){if(arguments.length>bindings.length)throw new SQLiteBindOrColumnIndexOutOfRangeException("Too many SQL bind arguments");System.arraycopy(arguments,0,bindings,0,arguments.length);}
        } catch(RuntimeException error){database.releaseReference();throw error;}
    }
    private synchronized void bind(int index,Object value) {
        withProgram(()->{if(index<1||index>bindings.length)throw new SQLiteBindOrColumnIndexOutOfRangeException("SQL bind index is out of range");bindings[index-1]=value;return null;});
    }
    public void bindNull(int index) { bind(index,null); }
    public void bindLong(int index,long value) { bind(index,value); }
    public void bindDouble(int index,double value) { bind(index,value); }
    public void bindString(int index,String value) { if(value==null)throw new IllegalArgumentException("SQL string binding is null");bind(index,value); }
    public void bindBlob(int index,byte[] value) { if(value==null)throw new IllegalArgumentException("SQL blob binding is null");bind(index,value.clone()); }
    public synchronized void clearBindings() {withProgram(()->{java.util.Arrays.fill(bindings,null);return null;});}
    public void bindAllArgsAsStrings(String[] values) {
        if(values==null)return;
        for(int i=values.length-1;i>=0;i--)if(values[i]==null)bindNull(i+1);else bindString(i+1,values[i]);
    }
    protected synchronized Object[] arguments() { return bindings.clone(); }
    protected <T> T withProgram(java.util.function.Supplier<T> action) {
        acquireReference();try{return action.get();}finally{releaseReference();}
    }
    @Override protected void onAllReferencesReleased() { database.releaseReference(); }
}
