package android.database.sqlite;

import android.content.ContentValues;
import android.database.Cursor;
import android.database.MatrixCursor;
import java.io.File;
import java.sql.*;
import java.util.*;
import java.util.concurrent.locks.ReentrantLock;
import org.sqlite.SQLiteConfig;
import org.sqlite.SQLiteConnection;
import org.sqlite.SQLiteOpenMode;

/** Android SQL contracts backed by the bundled, native Windows SQLite engine. */
public class SQLiteDatabase extends SQLiteClosable {
    public static final int OPEN_READWRITE=0,OPEN_READONLY=1,NO_LOCALIZED_COLLATORS=16;
    public static final int CREATE_IF_NECESSARY=0x10000000,ENABLE_WRITE_AHEAD_LOGGING=0x20000000;
    public static final int CONFLICT_NONE=0,CONFLICT_ROLLBACK=1,CONFLICT_ABORT=2,CONFLICT_FAIL=3,CONFLICT_IGNORE=4,CONFLICT_REPLACE=5;
    private static final String[] CONFLICTS={""," OR ROLLBACK"," OR ABORT"," OR FAIL"," OR IGNORE"," OR REPLACE"};
    private static final int ROW_LIMIT=100_000;
    private static final long RESULT_LIMIT=32L*1024*1024;
    public interface CursorFactory { Cursor newCursor(SQLiteDatabase db,SQLiteCursorDriver driver,String editTable,SQLiteQuery query); }
    @FunctionalInterface interface SqlWork<T> { T run(Connection connection)throws java.sql.SQLException; }
    private static final class Transaction { boolean successful;boolean failed; }
    private final SQLiteConnection connection;
    private final String path;
    private final CursorFactory cursorFactory;
    private final boolean readOnly;
    private final ReentrantLock lock=new ReentrantLock(true);
    private final ArrayDeque<Transaction> transactions=new ArrayDeque<>();
    private volatile Thread transactionOwner;
    private volatile boolean open=true;

    private SQLiteDatabase(String requested,CursorFactory factory,int flags) {
        if(requested==null||requested.isBlank())throw new IllegalArgumentException("Database path is empty");
        path=requested.equals(":memory:")?requested:new File(requested).getAbsolutePath();cursorFactory=factory;readOnly=(flags&OPEN_READONLY)!=0;
        if(!path.equals(":memory:")) {
            File file=new File(path);boolean create=(flags&CREATE_IF_NECESSARY)!=0&&!readOnly;
            if(!file.exists()&&!create)throw new SQLiteCantOpenDatabaseException("Database does not exist");
            File parent=file.getParentFile();
            if(create&&parent!=null&&!parent.isDirectory()&&!parent.mkdirs())throw new SQLiteCantOpenDatabaseException("Database directory could not be created");
        }
        try {
            Class.forName("org.sqlite.JDBC");
            var config=new SQLiteConfig();
            for(var mode:List.of(SQLiteOpenMode.READONLY,SQLiteOpenMode.READWRITE,SQLiteOpenMode.CREATE,SQLiteOpenMode.NOMUTEX,SQLiteOpenMode.OPEN_URI))config.resetOpenMode(mode);
            config.setOpenMode(readOnly?SQLiteOpenMode.READONLY:SQLiteOpenMode.READWRITE);
            config.setOpenMode(SQLiteOpenMode.FULLMUTEX);
            if((flags&CREATE_IF_NECESSARY)!=0&&!readOnly)config.setOpenMode(SQLiteOpenMode.CREATE);
            config.setBusyTimeout(5000);config.setTransactionMode(SQLiteConfig.TransactionMode.EXCLUSIVE);
            if((flags&ENABLE_WRITE_AHEAD_LOGGING)!=0&&!readOnly&&!path.equals(":memory:"))config.setJournalMode(SQLiteConfig.JournalMode.WAL);
            connection=(SQLiteConnection)DriverManager.getConnection("jdbc:sqlite:"+path,config.toProperties());
        } catch(ClassNotFoundException missing) {throw new SQLiteException("SQLite JDBC runtime is unavailable",missing);}
          catch(java.sql.SQLException error) {throw failure(error);}
    }
    public static SQLiteDatabase openDatabase(String path,CursorFactory factory,int flags) { return new SQLiteDatabase(path,factory,flags); }
    public static SQLiteDatabase openOrCreateDatabase(String path,CursorFactory factory) { return openDatabase(path,factory,CREATE_IF_NECESSARY); }
    public static SQLiteDatabase openOrCreateDatabase(File path,CursorFactory factory) { return openOrCreateDatabase(path.getPath(),factory); }
    public static SQLiteDatabase create(CursorFactory factory) { return openOrCreateDatabase(":memory:",factory); }
    public String getPath() { return path; }
    public boolean isOpen() { return open; }
    public boolean isReadOnly() { return readOnly; }
    private void ensureOpen() { if(!open)throw new IllegalStateException("Database is closed"); }
    <T> T withConnection(SqlWork<T> action) {
        acquireReference();lock.lock();
        try {ensureOpen();return action.run(connection);}catch(java.sql.SQLException error){throw failure(error);}
        finally {lock.unlock();releaseReference();}
    }
    @Override protected void onAllReferencesReleased() {
        lock.lock();
        try {if(open){open=false;connection.close();}}
        catch(java.sql.SQLException error){throw failure(error);}finally{lock.unlock();}
    }
    static SQLiteException failure(java.sql.SQLException error) {
        int code=error.getErrorCode()&255;String message=error.getMessage();
        SQLiteException result=switch(code) {
            case 19->new SQLiteConstraintException(message);
            case 5,6->new SQLiteDatabaseLockedException(message);
            case 8->new SQLiteReadOnlyDatabaseException(message);
            case 14->new SQLiteCantOpenDatabaseException(message);
            case 11,26->new SQLiteDatabaseCorruptException(message);
            default->new SQLiteException(message);
        };
        result.initCause(error);return result;
    }
    static void bind(PreparedStatement statement,Object[] values)throws java.sql.SQLException {
        if(values==null)return;
        for(int i=0;i<values.length;i++) {
            Object value=values[i];int index=i+1;
            if(value==null)statement.setNull(index,Types.NULL);
            else if(value instanceof byte[] bytes)statement.setBytes(index,bytes);
            else if(value instanceof Boolean flag)statement.setLong(index,flag?1:0);
            else if(value instanceof Float||value instanceof Double)statement.setDouble(index,((Number)value).doubleValue());
            else if(value instanceof Number number)statement.setLong(index,number.longValue());
            else statement.setString(index,value.toString());
        }
    }
    int parameterCount(String sql) {return withConnection(db->{try(var statement=db.prepareStatement(sql)){return statement.getParameterMetaData().getParameterCount();}});}
    void execute(String sql,Object[] args) {
        withConnection(db->{try(var statement=db.prepareStatement(sql)){bind(statement,args);if(statement.execute())try(var rows=statement.getResultSet()){}return null;}});
    }
    int changedRows(String sql,Object[] args) {return withConnection(db->{try(var statement=db.prepareStatement(sql)){bind(statement,args);return statement.executeUpdate();}});}
    long insertedRow(String sql,Object[] args) {
        return withConnection(db->{
            try(var statement=db.prepareStatement(sql)) {
                bind(statement,args);if(statement.executeUpdate()==0)return -1L;
                try(var query=db.createStatement();var row=query.executeQuery("SELECT last_insert_rowid()")) {return row.next()?row.getLong(1):-1L;}
            }
        });
    }
    MatrixCursor rows(String sql,Object[] args) {
        return withConnection(db->{
            try(var statement=db.prepareStatement(sql)) {
                bind(statement,args);
                try(var rows=statement.executeQuery()) {
                    var metadata=rows.getMetaData();int columns=metadata.getColumnCount();String[] names=new String[columns];
                    for(int i=0;i<columns;i++)names[i]=metadata.getColumnLabel(i+1);
                    var cursor=new MatrixCursor(names);long bytes=0;
                    while(rows.next()) {
                        if(cursor.getCount()>=ROW_LIMIT)throw new SQLiteException("Query result exceeds the row limit");
                        Object[] values=new Object[columns];
                        for(int i=0;i<columns;i++) {
                            Object value=rows.getObject(i+1);values[i]=value;
                            bytes+=value instanceof byte[] data?data.length:value instanceof String text?text.length()*2L:16;
                        }
                        if(bytes>RESULT_LIMIT)throw new SQLiteException("Query result exceeds the byte limit");
                        cursor.addRow(values);
                    }
                    return cursor;
                }
            }
        });
    }
    public void execSQL(String sql) { execute(sql,null); }
    public void execSQL(String sql,Object[] args) { if(args==null)throw new IllegalArgumentException("Bind arguments are null");execute(sql,args); }
    public SQLiteStatement compileStatement(String sql) { return new SQLiteStatement(this,sql,null); }
    public Cursor rawQuery(String sql,String[] args) { return rawQueryWithFactory(null,sql,args,null); }
    public Cursor rawQueryWithFactory(CursorFactory factory,String sql,String[] args,String editTable) {
        return new SQLiteDirectCursorDriver(this,sql,editTable).query(factory==null?cursorFactory:factory,args);
    }
    public Cursor query(String table,String[] columns,String selection,String[] args,String groupBy,String having,String orderBy) {
        return query(false,table,columns,selection,args,groupBy,having,orderBy,null);
    }
    public Cursor query(String table,String[] columns,String selection,String[] args,String groupBy,String having,String orderBy,String limit) {
        return query(false,table,columns,selection,args,groupBy,having,orderBy,limit);
    }
    public Cursor query(boolean distinct,String table,String[] columns,String selection,String[] args,String groupBy,String having,String orderBy,String limit) {
        if(having!=null&&!having.isBlank()&&(groupBy==null||groupBy.isBlank()))throw new IllegalArgumentException("HAVING requires GROUP BY");
        var sql=new StringBuilder("SELECT ");if(distinct)sql.append("DISTINCT ");sql.append(columns==null||columns.length==0?"*":String.join(",",columns));sql.append(" FROM ").append(table);
        clause(sql," WHERE ",selection);clause(sql," GROUP BY ",groupBy);clause(sql," HAVING ",having);clause(sql," ORDER BY ",orderBy);clause(sql," LIMIT ",limit);
        return rawQuery(sql.toString(),args);
    }
    private static void clause(StringBuilder sql,String prefix,String value) {if(value!=null&&!value.isBlank())sql.append(prefix).append(value);}
    private static String identifier(String name) {return '"'+name.replace("\"","\"\"")+'"';}
    public long insert(String table,String nullColumn,ContentValues values) {try{return insertOrThrow(table,nullColumn,values);}catch(android.database.SQLException error){return -1;}}
    public long insertOrThrow(String table,String nullColumn,ContentValues values) {return insertWithOnConflict(table,nullColumn,values,CONFLICT_NONE);}
    public long replace(String table,String nullColumn,ContentValues values) {try{return replaceOrThrow(table,nullColumn,values);}catch(android.database.SQLException error){return -1;}}
    public long replaceOrThrow(String table,String nullColumn,ContentValues values) {return insertWithOnConflict(table,nullColumn,values,CONFLICT_REPLACE);}
    public long insertWithOnConflict(String table,String nullColumn,ContentValues values,int conflict) {
        if(conflict<0||conflict>=CONFLICTS.length)throw new IllegalArgumentException("Unknown conflict algorithm");
        var names=new ArrayList<String>();var args=new ArrayList<Object>();
        if(values!=null)for(var value:values.valueSet()){names.add(identifier(value.getKey()));args.add(value.getValue());}
        if(names.isEmpty()) {
            if(nullColumn==null)throw new SQLiteException("An empty insertion requires a null-column name");
            names.add(identifier(nullColumn));args.add(null);
        }
        String sql="INSERT"+CONFLICTS[conflict]+" INTO "+table+" ("+String.join(",",names)+") VALUES ("+String.join(",",Collections.nCopies(names.size(),"?"))+")";
        return insertedRow(sql,args.toArray());
    }
    public int update(String table,ContentValues values,String where,String[] args) {return updateWithOnConflict(table,values,where,args,CONFLICT_NONE);}
    public int updateWithOnConflict(String table,ContentValues values,String where,String[] args,int conflict) {
        if(values==null||values.size()==0)throw new IllegalArgumentException("Update values are empty");
        if(conflict<0||conflict>=CONFLICTS.length)throw new IllegalArgumentException("Unknown conflict algorithm");
        var fields=new ArrayList<String>();var bindings=new ArrayList<Object>();
        for(var entry:values.valueSet()){fields.add(identifier(entry.getKey())+"=?");bindings.add(entry.getValue());}
        if(args!=null)Collections.addAll(bindings,args);
        return changedRows("UPDATE"+CONFLICTS[conflict]+" "+table+" SET "+String.join(",",fields)+(where==null||where.isBlank()?"":" WHERE "+where),bindings.toArray());
    }
    public int delete(String table,String where,String[] args) {return changedRows("DELETE FROM "+table+(where==null||where.isBlank()?"":" WHERE "+where),args);}
    public int getVersion() {try(var statement=compileStatement("PRAGMA user_version")){return (int)statement.simpleQueryForLong();}}
    public void setVersion(int version) {execSQL("PRAGMA user_version="+version);}
    public boolean needUpgrade(int version) {return version>getVersion();}
    public boolean inTransaction() {return transactionOwner==Thread.currentThread();}
    public boolean isDbLockedByCurrentThread() {return lock.isHeldByCurrentThread();}
    public void beginTransaction() {begin(SQLiteConfig.TransactionMode.EXCLUSIVE);}
    public void beginTransactionNonExclusive() {begin(SQLiteConfig.TransactionMode.IMMEDIATE);}
    private void begin(SQLiteConfig.TransactionMode mode) {
        acquireReference();lock.lock();boolean begun=false;
        try {
            ensureOpen();
            if(!transactions.isEmpty()&&transactions.peek().successful)throw new IllegalStateException("A successful transaction must be ended before nesting");
            if(transactions.isEmpty()){connection.getConnectionConfig().setTransactionMode(mode);connection.setAutoCommit(false);transactionOwner=Thread.currentThread();}
            transactions.push(new Transaction());begun=true;
        } catch(java.sql.SQLException error){throw failure(error);}finally{if(!begun){lock.unlock();releaseReference();}}
    }
    public void setTransactionSuccessful() {
        if(!inTransaction()||transactions.isEmpty())throw new IllegalStateException("No transaction on this thread");
        if(transactions.peek().successful)throw new IllegalStateException("Transaction is already successful");transactions.peek().successful=true;
    }
    public void endTransaction() {
        if(!inTransaction()||transactions.isEmpty())throw new IllegalStateException("No transaction on this thread");
        Transaction transaction=transactions.pop();boolean success=transaction.successful&&!transaction.failed;
        try {
            if(!transactions.isEmpty()){if(!success)transactions.peek().failed=true;}
            else {
                try {
                    if(success)connection.commit();else connection.rollback();
                    connection.setAutoCommit(true);
                } catch(java.sql.SQLException error) {
                    try{connection.rollback();connection.setAutoCommit(true);}catch(java.sql.SQLException cleanup){error.addSuppressed(cleanup);open=false;try{connection.close();}catch(java.sql.SQLException closing){error.addSuppressed(closing);}}
                    throw failure(error);
                } finally {transactionOwner=null;}
            }
        } finally {lock.unlock();releaseReference();}
    }
    public boolean enableWriteAheadLogging() {
        if(readOnly||path.equals(":memory:"))return false;
        if(inTransaction())throw new IllegalStateException("Cannot change journal mode during a transaction");
        try(var statement=compileStatement("PRAGMA journal_mode=WAL")){return "wal".equalsIgnoreCase(statement.simpleQueryForString());}
    }
    public void disableWriteAheadLogging() {
        if(inTransaction())throw new IllegalStateException("Cannot change journal mode during a transaction");
        try(var statement=compileStatement("PRAGMA journal_mode=DELETE")){statement.simpleQueryForString();}
    }
    public boolean isWriteAheadLoggingEnabled() {try(var statement=compileStatement("PRAGMA journal_mode")){return "wal".equalsIgnoreCase(statement.simpleQueryForString());}}
    public void setForeignKeyConstraintsEnabled(boolean enabled) {
        if(inTransaction())throw new IllegalStateException("Cannot change foreign key mode during a transaction");execSQL("PRAGMA foreign_keys="+(enabled?"ON":"OFF"));
    }
}
