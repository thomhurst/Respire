import os
import shutil
from pathlib import PureWindowsPath


# WSL's launcher lives in System32 (and an App Execution Alias in WindowsApps). Running a workflow step
# through it keeps a handle on the working directory and does not run the step like the Linux runner.
WSL_LAUNCHER_DIRECTORIES = {"system32", "windowsapps"}


def posix_bash(search_path=None):
    """Return the absolute path of the first bash on the search path that is not a WSL launcher, or None."""
    windows = os.name == "nt"
    name = "bash.exe" if windows else "bash"
    entries = (os.environ.get("PATH", "") if search_path is None else search_path).split(os.pathsep)
    for directory in entries:
        if not directory or (windows and PureWindowsPath(directory).name.lower() in WSL_LAUNCHER_DIRECTORIES):
            continue
        # Given a path instead of a bare name, shutil.which does not also search the current directory on Windows.
        found = shutil.which(os.path.abspath(os.path.join(directory, name)))
        if found:
            return found
    return None
