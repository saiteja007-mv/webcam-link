namespace IPhoneCam.Transport;

public static class Reconnect
{
    /// <summary>Wait before retry number <paramref name="attempt"/> (0 = the first retry): 1 s, 2 s, 5 s, then 5 s forever.</summary>
    public static TimeSpan Delay(int attempt) => attempt switch
    {
        <= 0 => TimeSpan.FromSeconds(1),
        1 => TimeSpan.FromSeconds(2),
        _ => TimeSpan.FromSeconds(5),
    };
}
