using Orchestrarr.Core.Infrastructure;

namespace Orchestrarr.Core.Test.Infrastructure;

public sealed class TerraformVariableImagesTests
{
    private const string Variables = """
        variable "image_tags" {
          type = object({
            browser = string
            player  = string
          })
          default = {
            browser = "v2"
            player  = "1.5" # kept
            tool    = "3-cli"
          }
        }

        variable "proxy_tag" {
          default = "4.0.1"
        }
        """;

    private const string Main = """
        module "browser" {
          source = "./modules/app"
          image  = "example/browser"
          tag    = var.image_tags.browser
        }

        module "player" {
          source = "./modules/app"
          tag    = var.image_tags["player"]
          image  = "registry.example/media/player"
        }

        resource "docker_image" "tool" {
          name = "example/tool:${var.image_tags.tool}"
        }

        resource "docker_image" "proxy" {
          name = "example/proxy:${var.proxy_tag}"
        }
        """;

    private static IEnumerable<string> Read(string files) => TerraformVariableImages.Read(files).Select(image => image.Written);

    [Fact]
    public void An_image_whose_version_is_the_default_of_a_variable_is_read_with_that_version()
    {
        Read(Main + "\n" + Variables).Should().BeEquivalentTo("example/browser:v2", "registry.example/media/player:1.5", "example/tool:3-cli", "example/proxy:4.0.1");
    }

    [Fact]
    public void The_order_of_the_files_does_not_matter()
    {
        Read(Variables + "\n" + Main).Should().BeEquivalentTo(Read(Main + "\n" + Variables));
    }

    [Fact]
    public void A_version_that_no_default_gives_is_not_an_image()
    {
        const string noDefault = "variable \"image_tags\" {\n  type = map(string)\n}\n";

        Read(Main + "\n" + noDefault).Should().BeEmpty();
    }

    [Fact]
    public void A_name_and_a_version_of_two_blocks_are_never_put_together()
    {
        const string apart = "module \"a\" {\n  image = \"example/browser\"\n}\n\nmodule \"b\" {\n  tag = var.image_tags.player\n}\n";

        Read(apart + Variables).Should().BeEmpty();
    }

    [Fact]
    public void A_default_that_is_not_the_grammar_of_a_version_is_not_handed_on()
    {
        const string odd = "variable \"image_tags\" {\n  default = {\n    browser = \"v2'; rm -rf ~\"\n  }\n}\nmodule \"a\" {\n  image = \"example/browser\"\n  tag = var.image_tags.browser\n}\n";

        Read(odd).Should().BeEmpty();
    }

    [Fact]
    public void Files_with_Windows_line_ends_are_read_the_same()
    {
        Read((Main + "\n" + Variables).Replace("\n", "\r\n", StringComparison.Ordinal)).Should().BeEquivalentTo(Read(Main + "\n" + Variables));
    }

    [Fact]
    public void A_default_that_is_itself_an_expression_gives_no_version()
    {
        const string computed = "variable \"proxy_tag\" {\n  default = \"${local.proxy}\"\n}\nresource \"docker_image\" \"proxy\" {\n  name = \"example/proxy:${var.proxy_tag}\"\n}\n";

        Read(computed).Should().BeEmpty();
    }
}
