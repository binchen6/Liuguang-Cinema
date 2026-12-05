package android.widget;

import android.database.DataSetObserver;
import android.view.View;
import android.view.ViewGroup;
import java.util.*;

/** Dataset notifications and adapter defaults. Concrete adapters supply their own actual rows. */
public abstract class BaseAdapter implements ListAdapter,SpinnerAdapter {
    private final List<DataSetObserver> observers=new ArrayList<>();
    public boolean hasStableIds() {return false;}
    public void registerDataSetObserver(DataSetObserver observer) {
        if(observer==null)throw new IllegalArgumentException("Observer is null");
        synchronized(observers){if(observers.contains(observer))throw new IllegalStateException("Observer is already registered");observers.add(observer);}
    }
    public void unregisterDataSetObserver(DataSetObserver observer) {synchronized(observers){observers.remove(observer);}}
    private List<DataSetObserver> snapshot() {synchronized(observers){return List.copyOf(observers);}}
    public void notifyDataSetChanged() {for(var observer:snapshot())observer.onChanged();}
    public void notifyDataSetInvalidated() {for(var observer:snapshot())observer.onInvalidated();}
    public boolean areAllItemsEnabled() {return true;}
    public boolean isEnabled(int position) {return true;}
    public View getDropDownView(int position,View convertView,ViewGroup parent) {return getView(position,convertView,parent);}
    public int getItemViewType(int position) {return 0;}
    public int getViewTypeCount() {return 1;}
    public boolean isEmpty() {return getCount()==0;}
}
