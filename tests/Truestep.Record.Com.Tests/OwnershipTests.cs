using System.Reflection;
using Xunit;
using ComApi = Truestep.Record.Com.Com;

namespace Truestep.Record.Com.Tests;

/// <summary>
/// Ownership semantics on Linux, using managed stand-ins (Marshal.IsComObject = false, so nothing is really released;
/// <see cref="ComRelease.Observer"/> records what WOULD be released and in which order).
/// </summary>
[Collection("ComRelease observer")] // the observer and the leak registry are process-global
public class OwnershipTests : IDisposable
{
    private readonly long _mark = ComLeakTracker.Mark();
    private readonly List<object> _released = new();

    public OwnershipTests() { ComRelease.Observer = o => { lock (_released) _released.Add(o); }; }

    public void Dispose()
    {
        ComRelease.Observer = null;
        ComLeakTracker.AssertNoLeaks(_mark); // every test must leave zero live owners/scopes
    }

    private sealed class Fake(string name) { public override string ToString() => name; }

    [Fact]
    public void OwnerReleasesExactlyOnce_DoubleDisposeIsSafe()
    {
        var a = new Fake("a");
        var owner = ComApi.CreateOwner(a)!;
        owner.Dispose();
        owner.Dispose();
        Assert.Single(_released, a);
        Assert.Throws<ObjectDisposedException>(() => owner.Value);
    }

    [Fact]
    public void ScopeReleasesInReverseOrder_AndDetachTransfersOwnership()
    {
        var (a, b, c) = (new Fake("a"), new Fake("b"), new Fake("c"));
        IComOwner<Fake>? detached;
        using (var scope = new ComScope("t"))
        {
            scope.TakeOwnership(a);
            var bb = scope.TakeOwnership(b);
            scope.TakeOwnership(c);
            detached = scope.Detach(bb);
            Assert.Equal(2, scope.Count);
        }
        Assert.Equal(new object[] { c, a }, _released);
        Assert.Same(b, detached!.Value);          // still alive: now owned by us
        detached.Dispose();
        Assert.Equal(new object[] { c, a, b }, _released);
    }

    [Fact]
    public void BorrowFromAReleasedOwnerFailsDeterministically()
    {
        var owner = ComApi.CreateOwner(new Fake("x"))!;
        var exception = Xunit.Record.Exception(() =>
        {
            var borrowed = owner.Borrow();
            owner.Dispose();
            _ = borrowed.Value; // would be "separated from its underlying RCW" with a real RCW
        });
        Assert.IsType<ObjectDisposedException>(exception);
    }

    [Fact]
    public void AddRefToOwnerIsAnIndependentOwner()
    {
        var x = new Fake("x");
        IComOwner<Fake> second;
        using (var first = ComApi.CreateOwner(x)!)
            second = first.Borrow().AddRefToOwner();
        Assert.Same(x, second.Value);             // first released, second still valid
        second.Dispose();
        Assert.Equal(new object[] { x, x }, _released);
    }

    [Fact]
    public void LeakTrackerReportsUndisposedOwnersWithCreationSite()
    {
        var mark = ComLeakTracker.Mark();
        var leaked = ComApi.CreateOwner(new Fake("leak"), "unit-test-origin")!;
        var ex = Assert.Throws<InvalidOperationException>(() => ComLeakTracker.AssertNoLeaks(mark));
        Assert.Contains("unit-test-origin", ex.Message);
        if (ComLeakTracker.StacksEnabled) Assert.Contains(nameof(LeakTrackerReportsUndisposedOwnersWithCreationSite), ex.Message);
        leaked.Dispose();
        ComLeakTracker.AssertNoLeaks(mark);
    }

    [Fact]
    public void UndisposedScopeIsALeakToo()
    {
        var mark = ComLeakTracker.Mark();
        var scope = new ComScope("forgotten");
        Assert.Single(ComLeakTracker.Snapshot(mark), e => e.Kind == "ComScope" && e.Origin == "forgotten");
        scope.Dispose();
    }
}

/// <summary>Shape of the API, so the compiler / analyzers keep protecting us.</summary>
public class OwnershipApiTests
{
    [Fact]
    public void ComBorrowedIsARefStructWithoutReleaseApi()
    {
        var t = typeof(ComBorrowed<object>);
        Assert.True(t.IsByRefLike, "ComBorrowed must be a ref struct (no fields/lambdas/boxing/await)");
        Assert.False(typeof(IDisposable).IsAssignableFrom(t));
        var names = t.GetMethods(BindingFlags.Public | BindingFlags.Instance).Select(m => m.Name).ToList();
        Assert.DoesNotContain(names, n => n.Contains("Release") || n == "Dispose");
    }

    /// <summary>
    /// CA2000 treats a cross-assembly call result as "created here" only for `new` and methods named Create*/Open*.
    /// So every Truestep.Record.Com API that hands out ownership must use those prefixes, or a dropped owner would not break the build.
    /// </summary>
    [Fact]
    public void OwnerReturningApisAreNamedCreateOrOpen_SoCa2000TracksThem()
    {
        var allowed = new HashSet<string>
        {
            "ComScope.Detach",                // returns ownership from a scope (documented; CA2000 does not track it)
            "ComBorrowed`1.AddRefToOwner",    // the single escape hatch (greppable; CA2000 does not track it)
            "Com.AddRef",                     // internal implementation of AddRefToOwner
        };
        var bad = typeof(ComApi).Assembly.GetTypes()
            .Where(t => t.IsPublic || t.IsNestedPublic)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && typeof(IDisposable).IsAssignableFrom(m.ReturnType))
                .Select(m => (t, m)))
            .Where(x => !x.m.Name.StartsWith("Create", StringComparison.Ordinal) && !x.m.Name.StartsWith("Open", StringComparison.Ordinal))
            .Select(x => $"{x.t.Name}.{x.m.Name}")
            .Where(n => !allowed.Contains(n))
            .ToList();
        Assert.True(bad.Count == 0, "owner-returning methods not named Create*/Open*: " + string.Join(", ", bad));
    }
}
