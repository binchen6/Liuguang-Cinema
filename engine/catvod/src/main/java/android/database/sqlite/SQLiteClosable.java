package android.database.sqlite;

/** A resource remains alive until its owner and every active operation release it. */
public abstract class SQLiteClosable implements java.io.Closeable {
    private int references=1;
    private boolean ownerClosed;
    protected abstract void onAllReferencesReleased();
    protected void onAllReferencesReleasedFromContainer() { onAllReferencesReleased(); }
    public synchronized void acquireReference() {
        if(references<=0)throw new IllegalStateException("SQLite resource is closed");
        references++;
    }
    public void releaseReference() { release(false); }
    public void releaseReferenceFromContainer() { release(true); }
    private void release(boolean container) {
        boolean disposed;
        synchronized(this) { if(references<=0)return;disposed=--references==0; }
        if(disposed) {if(container)onAllReferencesReleasedFromContainer();else onAllReferencesReleased();}
    }
    @Override public void close() {
        synchronized(this) {if(ownerClosed)return;ownerClosed=true;}
        releaseReference();
    }
}
