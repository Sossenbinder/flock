# Test frameworks

MSTest, NUnit, TUnit and xUnit.net v3 on Microsoft.Testing.Platform, one project each, with a parameterised test and a test that
fails once and passes on flock's retry. CI runs it with `flock test`; the virtual machines of [sandbox/vms](../../sandbox/vms/README.md)
use it as their repository.

It is a sample inside flock's own repository, so copy it out first:

```sh
cp -r samples/frameworks ~/frameworks && cd ~/frameworks
git init -q
flock test
```
