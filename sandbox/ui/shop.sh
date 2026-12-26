#!/usr/bin/env bash
# A made-up shop with four test projects, for screenshots and for trying flock out: 60 tests that wait instead of
# working, three minutes in all. One is flaky; with FAIL=1 one fails for good.
#   sandbox/ui/shop.sh <directory>       then: cd <directory> && flock test
set -euo pipefail
dir="${1:?where to?}"
mkdir -p "$dir" && cd "$dir"
printf 'bin/\nobj/\n' > .gitignore
cat > .flock.json <<'X' # more pieces than this suite needs, so that there is something to see
{ "repoName": "Shop", "projects": { "Shop.Orders.Tests": { "shards": 3 }, "Shop.Billing.Tests": { "shards": 2 }, "Shop.Catalog.Tests": { "shards": 3 } } }
X
cat > Directory.Build.props <<'X'
<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.0.1" />
    <PackageReference Include="xunit" Version="2.9.3" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
    <Using Include="Xunit" />
  </ItemGroup>
</Project>
X
class() { # project class milliseconds test...
  local project="$1" class="$2" ms="$3" t; shift 3
  mkdir -p "tests/$project"
  echo '<Project Sdk="Microsoft.NET.Sdk" />' > "tests/$project/$project.csproj"
  {
    echo "namespace $project;"
    echo "public class $class"
    echo "{"
    for t in "$@"; do echo "    [Fact] public Task $t() => Task.Delay($((ms * 3)));"; done
    [ "$class" != RefundTests ] || cat <<'X'

    [Fact]
    public async Task Refund_arrives_within_the_deadline()
    {
        await Task.Delay(400);
        // Fails on its first attempt: flock gives every attempt an id that ends in a1, a2, ...
        if (Environment.GetEnvironmentVariable("FLOCK_SHARD_ID")?.EndsWith("a1") == true)
            Assert.Fail("the refund took 5.2 s, expected at most 5 s");
    }
X
    [ "$class" != InvoiceTests ] || [ -z "${FAIL:-}" ] || cat <<'X'

    [Fact]
    public void Rounds_the_total_to_cents() => Assert.Equal(19.99m, 19.98m);
X
    echo "}"
  } > "tests/$project/$class.cs"
}
class Shop.Orders.Tests CartTests 700 Adds_an_item Removes_an_item Merges_equal_items Keeps_the_price_of_the_day Expires_after_a_week Refuses_zero_items
class Shop.Orders.Tests CheckoutTests 1300 Needs_an_address Needs_a_payment Reserves_stock Releases_stock_on_failure Sends_a_confirmation Survives_a_double_click Takes_a_voucher
class Shop.Orders.Tests OrderHistoryTests 900 Lists_newest_first Pages_by_twenty Hides_deleted_orders Finds_by_number Exports_a_year
class Shop.Orders.Tests CancellationTests 1100 Cancels_before_shipping Refuses_after_shipping Tells_the_warehouse Refunds_the_customer
class Shop.Billing.Tests InvoiceTests 800 Numbers_are_consecutive Shows_the_tax Uses_the_customers_language Credits_a_return Archives_for_ten_years
class Shop.Billing.Tests RefundTests 1200 Refunds_in_full Refunds_in_part Refuses_a_second_refund Goes_to_the_same_card
class Shop.Billing.Tests ReminderTests 1500 First_after_fourteen_days Second_with_a_fee Stops_when_paid Skips_disputed_invoices
class Shop.Catalog.Tests SearchTests 1000 Finds_by_name Finds_by_ean Forgives_a_typo Ranks_exact_matches_first Filters_by_price Filters_by_brand
class Shop.Catalog.Tests ImportTests 1900 Reads_a_supplier_file Skips_unknown_columns Reports_bad_rows Is_repeatable Handles_ten_thousand_rows
class Shop.Catalog.Tests PriceTests 600 Applies_a_discount Never_goes_below_zero Changes_at_midnight Rounds_to_cents Shows_the_old_price
class Shop.Shipping.Tests LabelTests 900 Prints_a_label Prints_a_customs_form Splits_heavy_orders Checks_the_postcode
class Shop.Shipping.Tests TrackingTests 1400 Follows_a_parcel Notices_a_delay Handles_an_unknown_carrier Tells_the_customer
[ -d .git ] || git init -q -b main
git add -A
git -c user.name=shop -c user.email=shop@localhost -c commit.gpgsign=false commit -qm "The shop" || true
