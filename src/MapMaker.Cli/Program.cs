using System.CommandLine;
using MapMaker.Cli;
using MapMaker.Configuration;

var configOption = new Option<string>("--config", "-c")
{
    Description = "Path of the configuration file.",
    DefaultValueFactory = _ => Commands.DefaultConfigFile,
    Recursive = true,
};
var noRestoreOption = new Option<bool>("--no-restore")
{
    Description = "Do not run 'dotnet restore' before loading the project.",
    Recursive = true,
};
var configurationOption = new Option<string?>("--configuration")
{
    Description = "Build configuration used to evaluate the project (default: Debug).",
    Recursive = true,
};
var verboseOption = new Option<bool>("--verbose", "-v")
{
    Description = "Show informational messages.",
    Recursive = true,
};

CommonOptions Common(ParseResult r) => new(
    r.GetValue(configOption) ?? Commands.DefaultConfigFile,
    !r.GetValue(noRestoreOption),
    r.GetValue(configurationOption),
    r.GetValue(verboseOption));

var root = new RootCommand("MapMaker: generates plain C# mapping code between types, and migrates AutoMapper profiles to it.");
root.Options.Add(configOption);
root.Options.Add(noRestoreOption);
root.Options.Add(configurationOption);
root.Options.Add(verboseOption);

// init
var initProject = new Option<string?>("--project", "-p") { Description = "The .csproj whose types are mapped (default: the only one in the folder)." };
var initNamespace = new Option<string?>("--namespace", "-n") { Description = "Namespace of the generated mapper classes." };
var initOutput = new Option<string?>("--output", "-o") { Description = "Folder for the generated files, relative to the configuration (default: Mapping)." };
var initForce = new Option<bool>("--force") { Description = "Overwrite an existing configuration." };
var init = new Command("init", "Create a mapmaker.json configuration.") { initProject, initNamespace, initOutput, initForce };
init.SetAction(r => Commands.Init(Common(r), r.GetValue(initProject), r.GetValue(initNamespace), r.GetValue(initOutput), r.GetValue(initForce)));
root.Subcommands.Add(init);

// add
var addSource = new Argument<string>("source") { Description = "Source type, e.g. Order or MyApp.Domain.Order." };
var addDestination = new Argument<string>("destination") { Description = "Destination type, e.g. OrderDto." };
var addMapper = new Option<string?>("--mapper", "-m") { Description = "Mapper class that receives the map (created when missing)." };
var addMethods = new Option<string[]>("--methods")
{
    Description = "Methods to generate: create, update, projection, collection (default: create).",
    AllowMultipleArgumentsPerToken = true,
};
var addReverse = new Option<bool>("--reverse") { Description = "Also generate the map from destination back to source." };
var addName = new Option<string?>("--name") { Description = "Name of the create method (default: To{Destination})." };
var add = new Command("add", "Add a map between two types to the configuration.") { addSource, addDestination, addMapper, addMethods, addReverse, addName };
add.SetAction(r => Commands.Add(Common(r), r.GetValue(addSource)!, r.GetValue(addDestination)!, r.GetValue(addMapper),
    SplitList(r.GetValue(addMethods)), r.GetValue(addReverse), r.GetValue(addName)));
root.Subcommands.Add(add);

// generate
var noVerify = new Option<bool>("--no-verify") { Description = "Skip compiling the generated code against the project." };
var generate = new Command("generate", "Generate the mapping code (overwrites *.g.cs, adds missing hook stubs to the hand-written files).") { noVerify };
generate.SetAction((r, ct) => Commands.GenerateAsync(Common(r), check: false, verify: !r.GetValue(noVerify), ct));
root.Subcommands.Add(generate);

// check
var check = new Command("check", "Verify that the generated code is up to date and compiles; writes nothing. For CI.");
check.SetAction((r, ct) => Commands.GenerateAsync(Common(r), check: true, verify: true, ct));
root.Subcommands.Add(check);

// info
var info = new Command("info", "Show the detected targets and what the generated code may use.");
info.SetAction((r, ct) => Commands.InfoAsync(Common(r), ct));
root.Subcommands.Add(info);

// import-automapper
var importProject = new Option<string?>("--project", "-p") { Description = "The .csproj containing the AutoMapper profiles (default: the only one in the folder)." };
var importNamespace = new Option<string?>("--namespace", "-n") { Description = "Namespace of the generated mapper classes (default: the profiles' namespaces)." };
var importOutput = new Option<string?>("--output", "-o") { Description = "Folder for the generated files, relative to the configuration (default: Mapping)." };
var importMethods = new Option<string[]>("--methods")
{
    Description = "Methods generated for every map in addition to those found in use (default: create).",
    AllowMultipleArgumentsPerToken = true,
};
var importNoScan = new Option<bool>("--no-usages") { Description = "Do not scan the project for IMapper.Map / ProjectTo calls." };
var importNoGenerate = new Option<bool>("--no-generate") { Description = "Only write the configuration." };
var importForce = new Option<bool>("--force") { Description = "Replace an existing configuration." };
var importReport = new Option<string?>("--report") { Description = "Path of the migration notes (default: automapper-migration.md next to the configuration)." };
var import = new Command("import-automapper", "Create a configuration (and code) from the AutoMapper profiles in a project.")
{
    importProject, importNamespace, importOutput, importMethods, importNoScan, importNoGenerate, importForce, importReport,
};
import.SetAction((r, ct) => Commands.ImportAutoMapperAsync(Common(r), r.GetValue(importProject), r.GetValue(importNamespace), r.GetValue(importOutput),
    SplitList(r.GetValue(importMethods)), !r.GetValue(importNoScan), !r.GetValue(importNoGenerate), r.GetValue(importForce), r.GetValue(importReport), ct));
root.Subcommands.Add(import);

try
{
    return await root.Parse(args).InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
}
catch (MapMakerException ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return ExitCodes.Errors;
}

static IReadOnlyList<string>? SplitList(string[]? values) =>
    values?.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
