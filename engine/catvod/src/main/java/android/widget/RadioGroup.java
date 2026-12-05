package android.widget;

import android.content.Context;
import android.view.View;

/** Ordered, exclusive choice metadata with the SDK group/listener type hierarchy. */
public class RadioGroup extends LinearLayout {
    public interface OnCheckedChangeListener { void onCheckedChanged(RadioGroup group, int checkedId); }
    private int checkedId = View.NO_ID;
    private boolean changing;
    private OnCheckedChangeListener listener;
    public RadioGroup(Context context) { super(context); setOrientation(VERTICAL); }
    public void setOnCheckedChangeListener(OnCheckedChangeListener value) { listener = value; }
    public int getCheckedRadioButtonId() { return checkedId; }
    public void clearCheck() { check(View.NO_ID); }
    public void check(int id) {
        if (id != View.NO_ID && id == checkedId) return;
        changing = true;
        try {
            setButton(checkedId, false);
            setButton(id, true);
        } finally { changing = false; }
        recordChoice(id);
    }
    private void setButton(int id, boolean checked) {
        View child = findViewById(id);
        if (child instanceof RadioButton button) button.setChecked(checked);
    }
    private void recordChoice(int id) {
        checkedId = id;
        if (listener != null) listener.onCheckedChanged(this, id);
    }
    @Override protected void onViewAdded(View child) {
        if (!(child instanceof RadioButton button)) return;
        if (button.getId() == View.NO_ID) button.setId(View.generateViewId());
        button.setOnCheckedChangeWidgetListener((source, value) -> {
            if (changing) return;
            changing = true;
            try { setButton(checkedId, false); } finally { changing = false; }
            recordChoice(source.getId());
        });
        if (button.isChecked()) check(button.getId());
    }
    @Override protected void onViewRemoved(View child) {
        if (child instanceof RadioButton button) button.setOnCheckedChangeWidgetListener(null);
    }
}
