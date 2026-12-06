package android.os;

import java.util.concurrent.Executor;
import java.util.concurrent.Executors;
import java.util.concurrent.FutureTask;

public abstract class AsyncTask<Params, Progress, Result> {
    public enum Status { PENDING, RUNNING, FINISHED }

    public static final Executor SERIAL_EXECUTOR = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "AsyncTask-Serial");
        t.setDaemon(true);
        return t;
    });
    public static final Executor THREAD_POOL_EXECUTOR = Executors.newCachedThreadPool(r -> {
        Thread t = new Thread(r, "AsyncTask-Pool");
        t.setDaemon(true);
        return t;
    });

    private volatile Status status = Status.PENDING;
    private volatile boolean cancelled;
    private volatile FutureTask<Result> future;

    protected void onPreExecute() { }
    protected abstract Result doInBackground(Params... params);
    protected void onProgressUpdate(Progress... values) { }
    protected void onPostExecute(Result result) { }
    protected void onCancelled(Result result) { onCancelled(); }
    protected void onCancelled() { }

    @SafeVarargs
    public final AsyncTask<Params, Progress, Result> execute(Params... params) {
        return executeOnExecutor(SERIAL_EXECUTOR, params);
    }

    @SafeVarargs
    public final AsyncTask<Params, Progress, Result> executeOnExecutor(Executor exec, Params... params) {
        status = Status.RUNNING;
        onPreExecute();
        FutureTask<Result> task = new FutureTask<>(() -> {
            Result result = doInBackground(params);
            status = Status.FINISHED;
            if (cancelled) onCancelled(result);
            else onPostExecute(result);
            return result;
        });
        this.future = task;
        exec.execute(task);
        return this;
    }

    public final boolean cancel(boolean mayInterruptIfRunning) {
        cancelled = true;
        FutureTask<Result> task = this.future;
        return task != null && task.cancel(mayInterruptIfRunning);
    }

    public final boolean isCancelled() { return cancelled; }
    public final Status getStatus() { return status; }

    public final Result get() throws Exception {
        FutureTask<Result> task = this.future;
        return task == null ? null : task.get();
    }

    @SafeVarargs
    protected final void publishProgress(Progress... values) {
        if (!cancelled) onProgressUpdate(values);
    }
}
