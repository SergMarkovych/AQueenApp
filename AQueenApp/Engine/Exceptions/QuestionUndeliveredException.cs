namespace AQueen.App.Engine.Exceptions;

// AB#866: the owner's question never reached them (Comms unreachable), so no answer can come.
// Still a TimeoutException: every await keeps its one safe-pause signal, and a caller that
// needs to tell "not delivered" from "not answered" catches this type first.
public sealed class QuestionUndeliveredException(string message) : TimeoutException(message);
