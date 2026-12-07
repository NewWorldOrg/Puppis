namespace Puppis.Driver.Logs;

public static class TimerBoundary
{
    public static TimerCallback Around(Action round, Action<Exception> failed) => _ => Run(round, failed);

    public static void Run(Action round, Action<Exception> failed)
    {
        try
        {
            round();
        }
        catch (Exception error)
        {
            failed(error);
        }
    }
}
