using NUnit.Framework;

namespace Commerce.BillingTests
{
    public class Checks
    {
        [Test] public void CanLoadBilling() => Assert.That(new Commerce.Billing.Marker(), Is.Not.Null);
    }
}
