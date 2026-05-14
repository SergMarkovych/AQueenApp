namespace AQueen.Tests;

public abstract class TestServiceBase
{
    protected readonly ServiceHelper _serviceHelper;

    protected TestServiceBase()
    {
        _serviceHelper = new ServiceHelper();
    }

    public T GetRequiredService<T>()
    {
        return _serviceHelper.GetRequiredService<T>();
    }
}
