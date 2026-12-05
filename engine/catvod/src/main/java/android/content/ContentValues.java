package android.content;

import java.util.*;

/** Typed SQL input values; persistence is implemented by SQLiteDatabase. */
public final class ContentValues {
    private final LinkedHashMap<String,Object> values;
    public ContentValues() { values=new LinkedHashMap<>(); }
    public ContentValues(int capacity) { values=new LinkedHashMap<>(capacity); }
    public ContentValues(ContentValues source) { values=new LinkedHashMap<>(source.values); }
    public void put(String key,String value) { values.put(key,value); }
    public void put(String key,Byte value) { values.put(key,value); }
    public void put(String key,Short value) { values.put(key,value); }
    public void put(String key,Integer value) { values.put(key,value); }
    public void put(String key,Long value) { values.put(key,value); }
    public void put(String key,Float value) { values.put(key,value); }
    public void put(String key,Double value) { values.put(key,value); }
    public void put(String key,Boolean value) { values.put(key,value); }
    public void put(String key,byte[] value) { values.put(key,value); }
    public void putNull(String key) { values.put(key,null); }
    public void putAll(ContentValues source) { values.putAll(source.values); }
    public Object get(String key) { return values.get(key); }
    public int size() { return values.size(); }
    public void remove(String key) { values.remove(key); }
    public void clear() { values.clear(); }
    public boolean containsKey(String key) { return values.containsKey(key); }
    public Set<Map.Entry<String,Object>> valueSet() { return values.entrySet(); }
    public Set<String> keySet() { return values.keySet(); }
    public String getAsString(String key) { Object value=get(key);return value==null?null:value.toString(); }
    public byte[] getAsByteArray(String key) { return get(key) instanceof byte[] bytes?bytes:null; }
    private <T> T number(String key,java.util.function.Function<Number,T> convert,java.util.function.Function<String,T> parse) {
        Object value=get(key);
        if(value==null)return null;
        if(value instanceof Number number)return convert.apply(number);
        try{return parse.apply(value.toString());}catch(NumberFormatException invalid){return null;}
    }
    public Long getAsLong(String key) { return number(key,Number::longValue,Long::valueOf); }
    public Integer getAsInteger(String key) { return number(key,Number::intValue,Integer::valueOf); }
    public Short getAsShort(String key) { return number(key,Number::shortValue,Short::valueOf); }
    public Byte getAsByte(String key) { return number(key,Number::byteValue,Byte::valueOf); }
    public Float getAsFloat(String key) { return number(key,Number::floatValue,Float::valueOf); }
    public Double getAsDouble(String key) { return number(key,Number::doubleValue,Double::valueOf); }
    public Boolean getAsBoolean(String key) {
        Object value=get(key);if(value==null)return null;
        if(value instanceof Boolean flag)return flag;
        if(value instanceof Number number)return number.intValue()!=0;
        return Boolean.valueOf(value.toString());
    }
    @Override public boolean equals(Object other) { return other instanceof ContentValues data&&values.equals(data.values); }
    @Override public int hashCode() { return values.hashCode(); }
    @Override public String toString() { return values.toString(); }
}
