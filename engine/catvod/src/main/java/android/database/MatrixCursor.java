package android.database;

import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.regex.Pattern;

/** An explicitly materialized result set, not a replacement for the SQLite storage engine. */
public class MatrixCursor extends AbstractCursor {
    private static final Pattern INTEGER=Pattern.compile("^\\s*([+-]?[0-9]+)");
    private static final Pattern FLOAT=Pattern.compile("^\\s*([+-]?(?:(?:[0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)(?:[eE][+-]?[0-9]+)?))");
    private final String[] columns;
    private final List<Object[]> rows;
    public MatrixCursor(String[] columns) { this(columns,16); }
    public MatrixCursor(String[] columns,int initialCapacity) { this.columns=columns.clone();rows=new ArrayList<>(Math.max(1,initialCapacity)); }
    public void addRow(Object[] values) {
        if(values.length!=columns.length)throw new IllegalArgumentException("Cursor column count mismatch");rows.add(copy(values));
    }
    public void addRow(Iterable<?> values) {
        var data=new ArrayList<Object>();for(Object value:values)data.add(value);addRow(data.toArray());
    }
    private static Object[] copy(Object[] values) {
        Object[] row=values.clone();for(int i=0;i<row.length;i++)if(row[i] instanceof byte[] bytes)row[i]=bytes.clone();return row;
    }
    public RowBuilder newRow() { Object[] values=new Object[columns.length];rows.add(values);return new RowBuilder(values); }
    public final class RowBuilder {
        private final Object[] row;private int next;
        private RowBuilder(Object[] row) { this.row=row; }
        public RowBuilder add(Object value) {
            if(next>=row.length)throw new CursorIndexOutOfBoundsException(next,row.length);row[next++]=value;return this;
        }
        public RowBuilder add(String name,Object value) { row[getColumnIndexOrThrow(name)]=value;return this; }
    }
    @Override public int getCount() { return rows.size(); }
    @Override public String[] getColumnNames() { return columns.clone(); }
    private Object value(int column) {
        checkPosition();if(column<0||column>=columns.length)throw new CursorIndexOutOfBoundsException(column,columns.length);return rows.get(mPos)[column];
    }
    @Override public String getString(int column) {
        Object value=value(column);return value==null?null:value instanceof byte[] bytes?new String(bytes,StandardCharsets.UTF_8):value.toString();
    }
    @Override public byte[] getBlob(int column) {
        Object value=value(column);return value==null?null:value instanceof byte[] bytes?bytes.clone():value.toString().getBytes(StandardCharsets.UTF_8);
    }
    @Override public long getLong(int column) {
        Object value=value(column);if(value==null)return 0;if(value instanceof Number number)return number.longValue();
        var match=INTEGER.matcher(value.toString());if(!match.find())return 0;
        try{return Long.parseLong(match.group(1));}catch(NumberFormatException overflow){return match.group(1).startsWith("-")?Long.MIN_VALUE:Long.MAX_VALUE;}
    }
    @Override public int getInt(int column) { return (int)getLong(column); }
    @Override public short getShort(int column) { return (short)getLong(column); }
    @Override public double getDouble(int column) {
        Object value=value(column);if(value==null)return 0;if(value instanceof Number number)return number.doubleValue();
        var match=FLOAT.matcher(value.toString());if(!match.find())return 0;
        try{return Double.parseDouble(match.group(1));}catch(NumberFormatException invalid){return 0;}
    }
    @Override public float getFloat(int column) { return (float)getDouble(column); }
    @Override public boolean isNull(int column) { return value(column)==null; }
    @Override public int getType(int column) {
        Object value=value(column);if(value==null)return FIELD_TYPE_NULL;if(value instanceof byte[])return FIELD_TYPE_BLOB;
        if(value instanceof Float||value instanceof Double)return FIELD_TYPE_FLOAT;if(value instanceof Number||value instanceof Boolean)return FIELD_TYPE_INTEGER;return FIELD_TYPE_STRING;
    }
}
