using AdamE.AppNav.Oahu.Hosting;
using Oahu;

namespace PresenterProbe.Android;

public sealed record BackCompletion(long RequestId, bool Unhandled);

[OahuContract]
public interface IDemoShellViewModel
{
    IOahuState<ShellTarget> Target { get; }
    IOahuState<string> Status { get; }
    IOahuState<BackCompletion> CompletedBack { get; }
    IOahuState<long> RejectedBack { get; }
    Task RequestBack(long request);
    void Report(NativeObservation observation);
    void RunCommand(string command);
    void RecordTrace(string message);
}

[OahuContract]
public interface IPageViewModel
{
    IOahuState<string> Title { get; }
}
