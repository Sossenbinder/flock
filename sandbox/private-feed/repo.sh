#!/usr/bin/env bash
# repo.sh <dir> <feed url>: a repository whose tests need the package Corp.Secret from that feed, and the package in <dir>/../feed
set -euo pipefail
dir=$1 url=$2; mkdir -p "$dir/Corp.Tests" "$dir/../feed" "$dir/../lib"
cat > "$dir/../lib/Corp.Secret.csproj" <<'X'
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Version>1.2.3</Version></PropertyGroup></Project>
X
echo 'namespace Corp; public static class Secret { public static int Answer => 42; }' > "$dir/../lib/Secret.cs"
dotnet pack "$dir/../lib" -o "$dir/../feed" -v q -nologo >&2
cd "$dir"
cat > nuget.config <<X
<configuration>
  <packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /><add key="corp" value="$url" allowInsecureConnections="true" /></packageSources>
  <packageSourceMapping><packageSource key="nuget.org"><package pattern="*" /></packageSource><packageSource key="corp"><package pattern="Corp.*" /></packageSource></packageSourceMapping>
</configuration>
X
cat > Corp.Tests/Corp.Tests.csproj <<'X'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Corp.Secret" Version="1.2.3" />
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
    <PackageReference Include="xunit" Version="2.9.3" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
  </ItemGroup>
</Project>
X
for i in 1 2 3 4; do echo "public class T$i { [Xunit.Fact] public void Uses_the_private_package() => Xunit.Assert.Equal(42, Corp.Secret.Answer); }" > "Corp.Tests/T$i.cs"; done
printf 'bin/\nobj/\n' > .gitignore
git init -q . && git add -A && git -c user.name=t -c user.email=t@localhost commit -qm one
