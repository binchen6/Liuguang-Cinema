package android.widget;

/** Explicit checked state inherited from CompoundButton; constructing it never toggles an option. */
public class Switch extends CompoundButton {
    private CharSequence textOn,textOff;
    private boolean showText=true;
    public Switch(android.content.Context context){super(context);}
    public Switch(android.content.Context context,android.util.AttributeSet attributes){super(context,attributes);}
    public Switch(android.content.Context context,android.util.AttributeSet attributes,int style){super(context,attributes,style);}
    public void setTextOn(CharSequence value){textOn=value;}
    public void setTextOff(CharSequence value){textOff=value;}
    public CharSequence getTextOn(){return textOn;}
    public CharSequence getTextOff(){return textOff;}
    public void setShowText(boolean value){showText=value;}
    public boolean getShowText(){return showText;}
}
