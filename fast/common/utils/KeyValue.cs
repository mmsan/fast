namespace fast.common.utils
{
  public class KeyValue
  {
    public string key { get; set; }
    public object value { get; set; }

    public KeyValue(string key, object value)
    {
      this.key = key;
      this.value = value;
    }
  }
}