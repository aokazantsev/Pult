namespace Pult
{
    internal interface IAgentSetup
    {
        string Id { get; }

        string Name { get; }

        string Change { get; }

        AgentSetupReport Look();

        AgentSetupReport Connect();

        AgentSetupReport Disconnect();
    }
}
