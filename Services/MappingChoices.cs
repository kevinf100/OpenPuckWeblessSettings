namespace OpenPuckWeblessSettings.Services;

public static class MappingChoices
{
    public static IReadOnlyList<ProfileChoice>? For(int type, int index)
    {
        if (index is 5 or 6 or 8) return [new("Off",0), new("On",1)];
        if (index == 7) return null;
        string[][] labels =
        [
            ["A","B","X","Y","LB","RB","L3","R3","Back","Start","Guide"],
            ["A","B","X","Y","L","R","L-Stick","R-Stick","Minus","Plus","Home"],
            ["Cross","Circle","Square","Triangle","L1","R1","L3","R3","Create","Options","PS"],
            ["Cross","Circle","Square","Triangle","L1","R1","L3","R3","Create","Options","PS"]
        ];
        var choices = new List<ProfileChoice> { new(index == 4 ? "Default (per-mode)" : "None",0) };
        choices.AddRange(labels[type].Select((label,i) => new ProfileChoice(label,(byte)(i+1))));
        choices.AddRange(new[] { "D-pad Up","D-pad Down","D-pad Left","D-pad Right" }.Select((label,i) => new ProfileChoice(label,(byte)(12+i))));
        if (type is 2 or 3) choices.Add(new("Touchpad Click",16));
        if (type == 3) choices.Add(new("Mute",17));
        if (type == 1) choices.Add(new("Capture / Screenshot",18));
        choices.Add(new(type == 1 ? "ZL" : type >= 2 ? "L2" : "LT",19));
        choices.Add(new(type == 1 ? "ZR" : type >= 2 ? "R2" : "RT",20));
        return choices;
    }
}
