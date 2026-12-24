using System.Collections.Generic;

using Flower.Controls;

using Xunit;

namespace Flower.Tests.Controls;

public class PhoneTextTests
{
    [Fact]
    public void Every_size_follows_the_phones_text_size_up_to_twice()
    {
        var resources = new Dictionary<object, object?>();
        PhoneText.Apply(resources, 1.5);
        Assert.Equal(24d, resources["PhoneText16"]);

        PhoneText.Apply(resources, 3);
        Assert.Equal(32d, resources["PhoneText16"]);

        PhoneText.Apply(resources, 1);
        Assert.Equal(16d, resources["PhoneText16"]);
    }

    // A heading in proportion would push the screen's content off it.
    [Fact]
    public void A_heading_grows_by_as_much_as_body_text_does()
    {
        Assert.Equal(PhoneText.Scaled(17, 2) - 17, PhoneText.Scaled(38, 2) - 38);
    }
}
