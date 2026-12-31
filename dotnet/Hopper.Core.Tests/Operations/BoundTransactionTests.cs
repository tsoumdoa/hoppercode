using rhino_zmq_poc;
using Xunit;

namespace Hopper.Core.Tests.Operations;

public sealed class BoundTransactionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Wire_can_detect_the_bound_document_until_completion_even_on_failure(bool fail)
    {
        const string key = "tsoumdoa.hoppercode.active-transaction.v1";
        object? Published() => (AppDomain.CurrentDomain.GetData(key) as WeakReference)?.Target;
        var state = new BoundTransactionState<object, byte[]>();
        var doc = new object();
        Assert.Null(Published());
        state.Begin(doc, []);
        Assert.Same(doc, Published());
        var exception = Record.Exception(() => state.Complete<bool>((bound, _) =>
        {
            Assert.Same(bound, Published());
            if (fail) throw new InvalidOperationException("commit failed");
            return true;
        }));
        if (fail) Assert.IsType<InvalidOperationException>(exception);
        else Assert.Null(exception);
        Assert.Null(Published());
    }
}
