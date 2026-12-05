package com.github.catvod.spider;

/** Owned offline fixture for the IPC preparation boundary; no network or account state. */
public final class PreparedSource extends com.github.catvod.crawler.Spider {
    private String mode;
    private int calls;
    @Override public void init(android.content.Context context,String ext)throws Exception {
        mode=ext;
        if("prepare-delay".equals(mode))Thread.sleep(6000);
        if("init-fails".equals(mode))throw new IllegalStateException("fixture initialization failed");
    }
    @Override public String homeContent(boolean filter)throws Exception {
        Thread.sleep("slow-response".equals(mode)?6500:1000);
        return "{\"class\":[],\"list\":[],\"calls\":"+(++calls)+"}";
    }
}
