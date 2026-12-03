namespace TGame.Server.Engine;

public abstract class SinglePointBase(string id) : EntityBase(id)
{
}

public abstract class ProcessSinglePointBase(string id) : SinglePointBase(id)
{
}
