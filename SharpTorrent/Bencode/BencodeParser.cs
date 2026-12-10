using System.Numerics;
using System.Globalization;
using System.Text;

namespace SharpTorrent.Bencode;

public class BencodeParser
{
   // global index to traverse the bencode
   private int _index  = 0;
   public byte[]? InfoBytes { get; private set; }
   
   public object ParseBencode(byte[] bencode)
   {
      return ParseBencodeCore(bencode, allowTrailingData: false, out _);
   }

   public object ParseBencodePrefix(byte[] bencode, out int consumedBytes)
   {
      return ParseBencodeCore(bencode, allowTrailingData: true, out consumedBytes);
   }

   private object ParseBencodeCore(byte[] bencode, bool allowTrailingData, out int consumedBytes)
   {
      _index = 0;
      InfoBytes = null;
      if (bencode.Length == 0) throw new FormatException($"Invalid bencode: Is empty");
      var parsedValue = ParseValue(bencode, isRoot: true);
      consumedBytes = _index;
      if (!allowTrailingData && _index != bencode.Length)
         throw new FormatException("Invalid bencode: trailing data after root value");
      switch (parsedValue)
      {
         case Dictionary<string, object> dictionary:
            return dictionary;
         case string stringValue:
            return stringValue;
         case int intValue:
            return intValue;
         case List<object> list:
            return list;
      }

      throw new FormatException("Invalid bencode: impossible to parse the bencode");
   }

   private object ParseValue(byte[] bencode, bool isRoot = false)
   {
      if (_index >= bencode.Length) throw new FormatException("Invalid bencode: unexpected end of input");
      var c = (char)(bencode[_index]);
      
      return c switch
      {
         'd' => HandleDictionary(bencode, isRoot),
         'i' => HandleInteger(bencode),
         'l' => HandleList(bencode),
         _ => HandleString(bencode)
      };
   }

   private Dictionary<string, object> HandleDictionary(byte[] bencode, bool isRoot)
   {
      _index++; // skip 'd'
      var result = new Dictionary<string, object>();

      while (_index < bencode.Length && bencode[_index] != 'e')
      {
        var key = HandleString(bencode);
        if (_index >= bencode.Length)
            throw new FormatException("Invalid bencode: unexpected end in dictionary");
        var valueStart = _index;
        object value;
        switch (key)
        {
           // pieces field or peers field in compact form contains string that cannot be parsed like a normal string as it would produce unpredictable result once converted again in bytes
           //  
           case "pieces":
              value = HandleNonUtf8String(bencode);
              break;
           case "id" or "info_hash" or "target" or "token" or "nodes" or "nodes6" or "t":
              value = HandleNonUtf8String(bencode);
              break;
           case "values":
              value = HandleByteStringList(bencode);
              break;
           case "peers" or "peers6":
                var startingIndex = _index;
                var peersValue = ParseValue(bencode);

                // BEP 23
                if (peersValue is string)
                {
                    _index = startingIndex;
                    value = HandleNonUtf8String(bencode);
                }
                else value = peersValue;
                break;
           default:
              value = ParseValue(bencode);
              break;
        }
        if (isRoot && key == "info")
           InfoBytes = bencode[valueStart.._index];
        result.Add(key, value);
      }

      if (_index >= bencode.Length) throw new FormatException("Invalid bencode: unterminated dictionary");

      _index++; // skip 'e'
      return result;
   }
   

   private List<object> HandleList(byte[] bencode)
   {
      // skip l
      _index++;
      
      List<object> toReturn = [];

      while (_index < bencode.Length && bencode[_index] != 'e')
      {
         var value = ParseValue(bencode);
         toReturn.Add(value);
      }
      if (_index >= bencode.Length) throw new FormatException("Invalid bencode: the list is not closed");
      
      // skip e
      _index++;
      
      return toReturn;
   }

   private List<object> HandleByteStringList(byte[] bencode)
   {
      if (_index >= bencode.Length || bencode[_index] != 'l')
         throw new FormatException("Invalid bencode: expected a list of byte strings");
      _index++;
      List<object> values = [];
      while (_index < bencode.Length && bencode[_index] != 'e')
         values.Add(HandleNonUtf8String(bencode));
      if (_index >= bencode.Length)
         throw new FormatException("Invalid bencode: unterminated byte string list");
      _index++;
      return values;
   }

   private string HandleString(byte[] bencode)
   {
      var start = _index;
      while (_index < bencode.Length && bencode[_index] >= '0' && bencode[_index] <= '9')
         _index++;
      
      // if start == _index then it means a lenght has not been extracted because there were no numeric chars
      if (start == _index) throw new FormatException($"Invalid bencode: string at index {_index} miss length");

      var length = ParseStringLength(bencode, start, _index);
      if (_index >= bencode.Length || bencode[_index] != ':')
         throw new FormatException("Invalid bencode: string miss : at index " + _index);
      if (length == 0)
      {
         // skip :
         _index++;
         return "";
      }
      
      if (length > bencode.Length - _index - 1)
         throw new FormatException($"Invalid bencode: current index: {_index}" +
                                   $"+ string length {length} exceed bencode length");

      // skip :
      _index++;

      var content = new ReadOnlySpan<byte>(bencode, _index, length);
      var result = Encoding.UTF8.GetString(content);
      _index += length;
      
      return result;
   }

   private long HandleInteger(byte[] bencode)
   {
      // skip i
      _index++;
      
      var start = _index;
      while (_index < bencode.Length && bencode[_index] != 'e') _index++;
      
      // index out of bounds, it misses the e for closing the integer 
      if (_index == bencode.Length) throw new FormatException("Invalid bencode: the dictionary is not closed");

      var number = new ReadOnlySpan<byte>(bencode, start, _index - start);
      if (number.IsEmpty) throw new FormatException("Invalid bencode: integer is empty");
      var digitStart = number[0] == '-' ? 1 : 0;
      if (digitStart == number.Length ||
          number[digitStart..].IndexOfAnyExceptInRange((byte)'0', (byte)'9') >= 0 ||
          (number.Length - digitStart > 1 && number[digitStart] == '0') ||
          (digitStart == 1 && number.Length == 2 && number[1] == '0') ||
          !long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var num))
         throw new FormatException("Invalid bencode: integer is invalid");
      
      // skip e
      _index++;

      return num;
   }
   
   private byte[] HandleNonUtf8String(byte[] bencode)
   {
      var start = _index;
      while (_index < bencode.Length && bencode[_index] >= '0' && bencode[_index] <= '9')
         _index++;
      
      // if start == _index then it means a lenght has not been extracted because there were no numeric chars
      if (start == _index) throw new FormatException($"Invalid bencode: string at index {_index} miss length");

      var length = ParseStringLength(bencode, start, _index);
      if (_index >= bencode.Length || bencode[_index] != ':')
         throw new FormatException("Invalid bencode: string miss : at index " + _index);
      if (length == 0)
      {
         // skip :
         _index++;
         return [];
      }
      
      if (length > bencode.Length - _index - 1)
         throw new FormatException($"Invalid bencode: current index: {_index}" +
                                   $"+ string length {length} exceed bencode length");

      // skip :
      _index++;

      var content = new ReadOnlySpan<byte>(bencode, _index, length);
      _index += length;
      
      return content.ToArray();
   }

   private static int ParseStringLength(byte[] bencode, int start, int end)
   {
      if (!int.TryParse(new ReadOnlySpan<byte>(bencode, start, end - start), out var length) || length < 0)
         throw new FormatException("Invalid bencode: invalid string length");
      return length;
   }
}