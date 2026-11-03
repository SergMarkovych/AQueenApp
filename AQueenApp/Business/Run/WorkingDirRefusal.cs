namespace AQueen.App.Business.Run
{
    // Why a run may not work in a folder: the RunErrorCodes value and the plain message the
    // start, project and resumed-drive checks return (AB#820).
    public sealed record WorkingDirRefusal(string Code, string Message);
}
