namespace Veyra.Labs.Environments;

/// <summary>Real Rocky Linux scripts for the boot tasks.</summary>
public static partial class RhcsaCatalog
{
    private static string? BootScript(string op, IReadOnlyDictionary<string, string> args) => op switch
    {
        // Nobody knows the password that is set, and the learner's account may no longer use sudo.
        "rhcsa_systems_lock_root" => "head -c 24 /dev/urandom | base64 | passwd --stdin root && gpasswd -d student wheel; rm -f /etc/sudoers.d/90-cloud-init-users /etc/sudoers.d/student; true",
        "rhcsa_systems_target" => $"systemctl set-default {args["target"]}",
        // The server is left waiting in rescue mode for a password that nobody has. sudo still works once it is up.
        // It goes last, and the machine is restarted after it.
        "rhcsa_systems_rescue_only" => "systemctl set-default rescue.target && head -c 24 /dev/urandom | base64 | passwd --stdin root",
        "rhcsa_systems_grub" => $"sed -i \"s/^GRUB_TIMEOUT=.*/GRUB_TIMEOUT={args["timeout"]}/\" /etc/default/grub && grub2-mkconfig -o /boot/grub2/grub.cfg",
        "rhcsa_systems_kernel_arg" => $"grubby --update-kernel=ALL --args={args["arg"]}",
        _ => null,
    };

    private static string? BootCheck(string type, IReadOnlyDictionary<string, string> args) => type switch
    {
        // Run after a restart, so answering at all means it started. It must not be waiting in rescue or emergency.
        "rhcsa_systems_boots" => "! systemctl is-active -q emergency.target && ! systemctl is-active -q rescue.target",
        "rhcsa_systems_default_target" => $"test \"$(systemctl get-default)\" = {args["target"]}",
        // The file is a piece of shell, and grub2-mkconfig reads it as one.
        "rhcsa_systems_grub_timeout" => $"grep -qE \"^ *set timeout={args["seconds"]}$\" /boot/grub2/grub.cfg && ( . /etc/default/grub && test \"$GRUB_TIMEOUT\" = {args["seconds"]} )",
        "rhcsa_systems_kernel_arg" => $"! grubby --info=ALL | awk \"/^kernel=/{{r=/rescue/}} /^args=/ && !r\" | grep -vqw -- {args["arg"]}",
        // "later=yes": nor a kernel that is installed later, which takes its options from /etc/kernel/cmdline.
        "rhcsa_systems_no_kernel_arg" => $"! grubby --info=ALL | grep ^args= | grep -qw -- {args["arg"]}" + (args.ContainsKey("later") ? $" && ! grep -qsw -- {args["arg"]} /etc/kernel/cmdline" : ""),
        "rhcsa_systems_root_password" =>
            $"echo {args["password"]} | runuser -u nobody -- su -c true root && test \"$(stat -c %C /etc/shadow | cut -d: -f3)\" = shadow_t && test ! -e /.autorelabel"
            + " && test \"$(getenforce)\" = Enforcing && grep -q ^SELINUX=enforcing /etc/selinux/config",
        _ => null,
    };
}
